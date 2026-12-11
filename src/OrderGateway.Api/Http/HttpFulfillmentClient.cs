using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OrderGateway.Api.Contracts;
using OrderGateway.Api.Integration;

namespace OrderGateway.Api.Http;

/// <summary>
/// Cliente HTTP do sistema de destino.
///
/// Responsabilidades desta classe, e só estas: montar a requisição, traduzir a
/// resposta HTTP para <see cref="FulfillmentOutcome"/> e devolver o resultado.
/// Retry, timeout e circuit breaker ficam no pipeline do HttpClient
/// (veja <c>Program.cs</c>), para não misturar política de resiliência com
/// tradução de contrato.
/// </summary>
public sealed class HttpFulfillmentClient : IFulfillmentClient
{
    private const string IdempotencyHeader = "Idempotency-Key";

    private readonly HttpClient _http;

    public HttpFulfillmentClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<FulfillmentResponse> SendAsync(
        OrderRequest order,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders")
        {
            Content = JsonContent.Create(order)
        };

        // O destino usa esta chave para não criar dois pedidos quando a mesma
        // requisição chega de novo (retry, timeout do lado do cliente, duplo clique).
        request.Headers.TryAddWithoutValidation(IdempotencyHeader, idempotencyKey);

        HttpResponseMessage response;

        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception excecao) when (FalhaDeTransporte(excecao, cancellationToken))
        {
            // O pipeline de resiliência esgota as tentativas e pode lançar:
            // HttpRequestException (conexão ou 5xx depois do último retry),
            // BrokenCircuitException (circuito aberto) e TimeoutRejectedException.
            // Tudo isso é "destino indisponível" do ponto de vista do cliente do
            // gateway. Sem este catch, a exceção sobe e o cliente recebe 500 —
            // um erro que parece culpa do gateway e não convida a tentar de novo.
            return new FulfillmentResponse(
                FulfillmentOutcome.Unavailable,
                Detail: $"Falha ao falar com o destino: {excecao.GetType().Name}: {excecao.Message}");
        }

        using (response)
        {
            return await TraduzirRespostaAsync(response, cancellationToken);
        }
    }

    /// <summary>
    /// Diz se a exceção é uma falha de transporte/indisponibilidade e não um
    /// cancelamento pedido pelo cliente.
    /// </summary>
    private static bool FalhaDeTransporte(Exception excecao, CancellationToken cancellationToken)
    {
        if (excecao is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return excecao is HttpRequestException
            or OperationCanceledException
            or TimeoutException
            or Polly.CircuitBreaker.BrokenCircuitException;
    }

    private static async Task<FulfillmentResponse> TraduzirRespostaAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Conflict)
        {
            // 409 também é sucesso do ponto de vista do cliente: significa que o
            // pedido já existia com aquela chave de idempotência. O corpo traz o
            // pedido original. Tratar 409 como erro faria o cliente reenviar para
            // sempre um pedido que já está registrado.
            var pedido = await LerOrderAsync(response, cancellationToken);

            if (pedido is not null)
            {
                return new FulfillmentResponse(FulfillmentOutcome.Created, pedido, (int)response.StatusCode);
            }

            return new FulfillmentResponse(
                FulfillmentOutcome.Unavailable,
                HttpStatus: (int)response.StatusCode,
                Detail: "O destino respondeu com sucesso, mas o corpo veio vazio ou ilegível.");
        }

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            var detalhe = await LerTextoComLimiteAsync(response, cancellationToken);

            return new FulfillmentResponse(
                FulfillmentOutcome.Rejected,
                HttpStatus: (int)response.StatusCode,
                Detail: detalhe);
        }

        // 5xx, 429 e qualquer outro status inesperado: o destino não cumpriu o
        // contrato. O cliente do gateway deve receber 503 para poder tentar de novo
        // depois — e a chave de idempotência protege esse novo envio.
        var corpo = await LerTextoComLimiteAsync(response, cancellationToken);

        return new FulfillmentResponse(
            FulfillmentOutcome.Unavailable,
            HttpStatus: (int)response.StatusCode,
            Detail: corpo);
    }

    private static async Task<OrderResult?> LerOrderAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<OrderResult>(
                cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lê o corpo de erro com limite de tamanho: um destino com problema pode
    /// devolver uma página de erro HTML de megabytes, e isso nunca deve acabar
    /// dentro da resposta do gateway.
    /// </summary>
    private static async Task<string> LerTextoComLimiteAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        const int limite = 300;

        var texto = await response.Content.ReadAsStringAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(texto))
        {
            return $"O destino respondeu {(int)response.StatusCode} sem corpo.";
        }

        return texto.Length <= limite ? texto : texto[..limite] + "…";
    }
}
