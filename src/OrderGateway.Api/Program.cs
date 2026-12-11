using System.Threading.RateLimiting;
using Microsoft.Extensions.Http.Resilience;
using OrderGateway.Api.Http;
using OrderGateway.Api.Idempotency;
using OrderGateway.Api.Integration;
using Polly;

var builder = WebApplication.CreateBuilder(args);

const string NomeDoCliente = "fulfillment";

var baseUrl = builder.Configuration["Fulfillment:BaseUrl"];

if (string.IsNullOrWhiteSpace(baseUrl))
{
    throw new InvalidOperationException(
        "Configure Fulfillment:BaseUrl (variável de ambiente Fulfillment__BaseUrl).");
}

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(opcoes =>
{
    var xml = Path.Combine(AppContext.BaseDirectory, "OrderGateway.Api.xml");
    if (File.Exists(xml))
    {
        opcoes.IncludeXmlComments(xml);
    }
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IIdempotencyStore>(servicos =>
    new InMemoryIdempotencyStore(
        TimeSpan.FromHours(24),
        servicos.GetRequiredService<TimeProvider>()));

builder.Services
    .AddHttpClient<IFulfillmentClient, HttpFulfillmentClient>(cliente =>
    {
        cliente.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        cliente.Timeout = TimeSpan.FromSeconds(10);
    })
    .AddResilienceHandler(NomeDoCliente, (pipeline, contexto) =>
    {
        // Retry só para falhas transitórias e para 5xx/408/429. Erros 4xx de
        // contrato (400/422) não entram: repetir um pedido que o destino considerou
        // inválido só gasta tempo e não muda o resultado.
        pipeline.AddRetry(new HttpRetryStrategyOptions
        {
            MaxRetryAttempts = 3,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            Delay = TimeSpan.FromMilliseconds(200),
            ShouldHandle = argumento => ValueTask.FromResult(
                argumento.Outcome.Exception is HttpRequestException
                || (argumento.Outcome.Result is { } resposta
                    && ((int)resposta.StatusCode >= 500
                        || resposta.StatusCode == System.Net.HttpStatusCode.RequestTimeout
                        || (int)resposta.StatusCode == 429)))
        });

        // Circuit breaker: depois de 5 falhas seguidas, para de tentar por 15s.
        // Sem isso, um destino fora do ar recebe a carga inteira, três vezes cada.
        pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
        {
            FailureRatio = 0.5,
            SamplingDuration = TimeSpan.FromSeconds(30),
            MinimumThroughput = 5,
            BreakDuration = TimeSpan.FromSeconds(15)
        });

        // Timeout por tentativa, além do timeout total do HttpClient.
        pipeline.AddTimeout(TimeSpan.FromSeconds(5));
    });

// Um limite de concorrência na borda evita que o gateway mande ao destino mais
// requisições simultâneas do que ele aguenta — o padrão que faz um serviço lento
// derrubar quem depende dele.
builder.Services.AddRateLimiter(opcoes =>
{
    opcoes.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opcoes.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(contexto =>
        RateLimitPartition.GetFixedWindowLimiter(
            "global",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 100,
                Window = TimeSpan.FromSeconds(10),
                QueueLimit = 20,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            }));
});

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI(opcoes =>
{
    opcoes.SwaggerEndpoint("/swagger/v1/swagger.json", "Order Gateway v1");
    opcoes.RoutePrefix = string.Empty;
});

app.UseRateLimiter();
app.MapControllers();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Run();

/// <summary>
/// Necessário para que os testes de integração possam usar WebApplicationFactory.
/// </summary>
public partial class Program;
