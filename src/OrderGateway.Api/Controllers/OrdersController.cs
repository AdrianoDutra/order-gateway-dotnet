using Microsoft.AspNetCore.Mvc;
using OrderGateway.Api.Contracts;
using OrderGateway.Api.Idempotency;
using OrderGateway.Api.Integration;

namespace OrderGateway.Api.Controllers;

/// <summary>
/// Ponto de entrada dos pedidos. Recebe do cliente, garante idempotência e
/// delega o envio ao sistema de fulfillment.
/// </summary>
[ApiController]
[Route("api/orders")]
[Produces("application/json")]
public sealed class OrdersController : ControllerBase
{
    private readonly IFulfillmentClient _fulfillment;
    private readonly IIdempotencyStore _idempotency;
    private readonly ILogger<OrdersController> _logger;

    public OrdersController(
        IFulfillmentClient fulfillment,
        IIdempotencyStore idempotency,
        ILogger<OrdersController> logger)
    {
        _fulfillment = fulfillment;
        _idempotency = idempotency;
        _logger = logger;
    }

    /// <summary>
    /// Cria um pedido no sistema de fulfillment.
    /// </summary>
    /// <remarks>
    /// A chave de idempotência vem no header <c>Idempotency-Key</c>. Se o mesmo
    /// cliente repetir a chamada com a mesma chave, a resposta original é devolvida
    /// e nada é enviado de novo ao destino.
    ///
    /// Se o header não vier, o gateway gera a chave a partir do conteúdo do pedido:
    /// dois corpos idênticos do mesmo cliente contam como o mesmo pedido.
    /// </remarks>
    /// <response code="201">Pedido criado no destino.</response>
    /// <response code="400">Pedido inválido — o destino recusou e repetir não resolve.</response>
    /// <response code="409">Chave já usada com um corpo diferente, ou pedido em processamento.</response>
    /// <response code="503">Destino indisponível; o cliente pode tentar de novo com a mesma chave.</response>
    [HttpPost]
    [ProducesResponseType(typeof(OrderResult), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Post(
        [FromBody] OrderRequest order,
        [FromHeader(Name = "Idempotency-Key")] string? chaveDoCliente,
        CancellationToken cancellationToken)
    {
        var chave = string.IsNullOrWhiteSpace(chaveDoCliente)
            ? IdempotencyKey.FromContent(order)
            : chaveDoCliente.Trim();

        var assinatura = IdempotencyKey.Fingerprint(order);

        var reserva = await _idempotency.TryReserveAsync(chave, assinatura, cancellationToken);

        switch (reserva.Estado)
        {
            case ReservaEstado.ChaveReutilizadaComOutroConteudo:
                return Conflict(CriarProblema(
                    StatusCodes.Status409Conflict,
                    "Chave de idempotência reutilizada",
                    "Esta Idempotency-Key já foi usada com um pedido diferente. " +
                    "Use uma chave nova para um pedido novo."));

            case ReservaEstado.JaConcluida:
                // Resposta guardada: devolve exatamente o que o cliente recebeu antes.
                return StatusCode(reserva.StatusGravado!.Value, reserva.CorpoGravado);

            case ReservaEstado.EmAndamento:
                // Outra requisição com a mesma chave está sendo processada agora.
                // 409 é mais honesto que fazer o cliente esperar sem prazo.
                return Conflict(CriarProblema(
                    StatusCodes.Status409Conflict,
                    "Pedido em processamento",
                    "Uma requisição com esta chave de idempotência está em andamento. " +
                    "Tente de novo em alguns segundos com a mesma chave."));
        }

        try
        {
            var resultado = await _fulfillment.SendAsync(order, chave, cancellationToken);

            switch (resultado.Outcome)
            {
                case FulfillmentOutcome.Created:
                    await _idempotency.CompleteAsync(
                        chave,
                        StatusCodes.Status201Created,
                        resultado.Order,
                        cancellationToken);

                    return StatusCode(StatusCodes.Status201Created, resultado.Order);

                case FulfillmentOutcome.Rejected:
                    await _idempotency.ReleaseAsync(chave, cancellationToken);

                    return BadRequest(CriarProblema(
                        StatusCodes.Status400BadRequest,
                        "Pedido recusado pelo destino",
                        resultado.Detail ?? "O sistema de fulfillment recusou o pedido."));

                default:
                    // Falha de infraestrutura: libera a chave para que o cliente
                    // possa tentar de novo com a mesma Idempotency-Key.
                    await _idempotency.ReleaseAsync(chave, cancellationToken);

                    _logger.LogWarning(
                        "Fulfillment indisponível para a chave {Chave}. Status {Status}. Detalhe: {Detalhe}",
                        chave, resultado.HttpStatus, resultado.Detail);

                    Response.Headers["Retry-After"] = "5";

                    return StatusCode(StatusCodes.Status503ServiceUnavailable, CriarProblema(
                        StatusCodes.Status503ServiceUnavailable,
                        "Destino indisponível",
                        "O sistema de fulfillment não respondeu. Tente de novo com a mesma Idempotency-Key."));
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Se der qualquer erro inesperado, a chave precisa ser liberada.
            // Sem isso, a chave fica presa em "em andamento" e o cliente nunca
            // mais consegue reenviar aquele pedido.
            await _idempotency.ReleaseAsync(chave, CancellationToken.None);
            throw;
        }
    }

    private static ProblemDetails CriarProblema(int status, string titulo, string detalhe) =>
        new()
        {
            Status = status,
            Title = titulo,
            Detail = detalhe
        };
}
