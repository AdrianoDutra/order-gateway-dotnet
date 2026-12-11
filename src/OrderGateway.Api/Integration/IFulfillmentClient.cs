namespace OrderGateway.Api.Integration;

/// <summary>
/// Contrato do sistema de destino (fulfillment).
///
/// O gateway depende desta abstração, nunca de um cliente HTTP concreto.
/// Isso permite trocar o destino — uma API interna, o WSO2 ou a 15ª integração
/// diferente do trimestre — sem tocar no controller nem nos testes de contrato.
/// </summary>
public interface IFulfillmentClient
{
    /// <summary>
    /// Envia o pedido ao sistema de destino.
    /// </summary>
    /// <param name="order">Pedido a enviar.</param>
    /// <param name="idempotencyKey">
    /// Chave que garante que um reenvio não crie um segundo pedido.
    /// O mesmo pedido enviado duas vezes com a mesma chave deve devolver
    /// o mesmo resultado, e o destino é quem garante isso.
    /// </param>
    /// <param name="cancellationToken">Cancelamento.</param>
    Task<FulfillmentResponse> SendAsync(
        Contracts.OrderRequest order,
        string idempotencyKey,
        CancellationToken cancellationToken);
}

/// <summary>
/// Resultado de uma tentativa de envio, já traduzido do HTTP para o domínio.
/// </summary>
/// <param name="Outcome">Como a chamada terminou.</param>
/// <param name="Order">Pedido criado, quando houve sucesso.</param>
/// <param name="HttpStatus">Status HTTP devolvido pelo destino, quando houve resposta.</param>
/// <param name="Detail">Mensagem legível sobre a falha.</param>
public sealed record FulfillmentResponse(
    FulfillmentOutcome Outcome,
    Contracts.OrderResult? Order = null,
    int? HttpStatus = null,
    string? Detail = null);

/// <summary>
/// As situações que o gateway sabe distinguir. Cada uma vira um status HTTP
/// diferente na resposta ao cliente — é essa tradução que o cliente precisa.
/// </summary>
public enum FulfillmentOutcome
{
    /// <summary>Pedido aceito pelo destino.</summary>
    Created,

    /// <summary>Requisição inválida (erro do cliente, não adianta repetir).</summary>
    Rejected,

    /// <summary>Destino indisponível ou lento depois de esgotadas as tentativas.</summary>
    Unavailable
}
