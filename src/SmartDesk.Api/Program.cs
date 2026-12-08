using System.Security.Cryptography.X509Certificates;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using SmartDesk.Api.Classification;
using SmartDesk.Api.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SmartDesk.Api.Endpoints;
using SmartDesk.Api.Errors;
using SmartDesk.Api.Security;
using SmartDesk.Application;
using SmartDesk.Application.Abstractions;
using SmartDesk.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Secretos montados por Docker en /run/secrets (un archivo por clave; los dobles guiones bajos equivalen a dos puntos)
builder.Configuration.AddKeyPerFile(directoryPath: "/run/secrets", optional: true);

// Cabeceras del proxy (Caddy): solo se confía en la red interna de Docker
builder.Services.Configure<ForwardedHeadersOptions>(opciones =>
{
    opciones.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    opciones.KnownProxies.Clear();
    opciones.KnownIPNetworks.Clear();
    opciones.KnownIPNetworks.Add(new System.Net.IPNetwork(System.Net.IPAddress.Parse("172.16.0.0"), 12));
});

builder.AddSmartDeskTelemetry();

var connectionString = builder.Configuration.GetConnectionString("SmartDesk")
    ?? throw new InvalidOperationException("Falta la cadena de conexión 'SmartDesk'.");

builder.Services.AddApplication();
builder.Services.AddHostedService<PendingClassificationWorker>();
builder.Services.AddInfrastructure(connectionString, builder.Configuration.GetSection("Ai"));
builder.Services.AddAnswerCache(builder.Configuration.GetConnectionString("Redis"));

// Health checks: readiness depende solo de la base de datos
builder.Services.AddHealthChecks().AddSmartDeskChecks();

// Claves de DataProtection persistentes y cifradas en reposo
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    var proteccion = builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));

    var rutaCertificado = builder.Configuration["DataProtection:CertificatePath"];
    if (!string.IsNullOrWhiteSpace(rutaCertificado))
    {
        if (!File.Exists(rutaCertificado))
            throw new InvalidOperationException($"No se encuentra el certificado de DataProtection en '{rutaCertificado}'.");

        var certificado = X509CertificateLoader.LoadPkcs12FromFile(
            rutaCertificado,
            builder.Configuration["DataProtection:CertificatePassword"]);
        proteccion.ProtectKeysWithCertificate(certificado);
    }
}

// Usuario actual: Application solo ve la interfaz; aquí se conecta con el token JWT
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();

// Autenticación: valida tokens JWT (emisor, audiencia y firma se leen de la configuración)
builder.Services.AddAuthentication().AddJwtBearer();

// Autorización: política "Agente" = el token debe incluir el rol "agente"
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(TicketEndpoints.AgentPolicy, policy => policy.RequireRole("agente"));

// Rate limiting: límite global por usuario (o IP) y política "ia" más estricta
var limites = builder.Configuration.GetSection("RateLimiting");
var globalPorMinuto = limites.GetValue("GlobalPermitPerMinute", 120);
var iaPorMinuto = limites.GetValue("IaPermitPerMinute", 10);

builder.Services.AddRateLimiter(opciones =>
{
    opciones.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Límite global: se aplica a todas las rutas excepto health checks
    opciones.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/health"))
            return RateLimitPartition.GetNoLimiter("salud");

        return RateLimitPartition.GetFixedWindowLimiter(ClaveDeCliente(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = globalPorMinuto,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0 // sin cola: se rechaza al instante
        });
    });

    // Política "ia": se activa con .RequireRateLimiting("ia") en los endpoints que llaman a Gemini
    opciones.AddPolicy("ia", ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ClaveDeCliente(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = iaPorMinuto,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));

    // Respuesta 429 en formato ProblemDetails, con cabecera Retry-After
    opciones.OnRejected = async (contexto, ct) =>
    {
        if (contexto.Lease.TryGetMetadata(MetadataName.RetryAfter, out var espera))
            contexto.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(espera.TotalSeconds).ToString();

        await Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Demasiadas peticiones",
                detail: "Has superado el límite de peticiones. Espera el tiempo indicado en Retry-After.")
            .ExecuteAsync(contexto.HttpContext);
    };
});

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.AddValidation();
builder.Services.AddOpenApi();

var app = builder.Build();

app.UseForwardedHeaders();

app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthentication();   // ¿quién eres?
app.UseRateLimiter();      // ¿cuántas peticiones llevas?
app.UseAuthorization();    // ¿qué puedes hacer?

app.MapGet("/", () => "SmartDesk API en marcha");
app.MapTicketEndpoints();
app.MapKnowledgeEndpoints();

// Health checks sin autenticación, para Docker y balanceadores
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();

app.Run();

// Clave de partición: usuario autenticado; si no lo hay, IP
static string ClaveDeCliente(HttpContext ctx) =>
    ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
    ?? ctx.Connection.RemoteIpAddress?.ToString()
    ?? "anonimo";