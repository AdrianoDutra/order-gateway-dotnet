namespace OrderGateway.Api.Contracts;

/// <summary>
/// Pedido recebido pelo gateway e repassado ao sistema de fulfillment.
/// </summary>
public sealed record OrderRequest
{
    /// <summary>Identificador do cliente que fez o pedido.</summary>
    public required string CustomerId { get; init; }

    /// <summary>Itens do pedido.</summary>
    public required IReadOnlyList<OrderItem> Items { get; init; }

    /// <summary>Valor total em centavos. Evita arredondamento de ponto flutuante.</summary>
    public required long TotalCents { get; init; }
}

/// <summary>
/// Item de um pedido.
/// </summary>
public sealed record OrderItem
{
    /// <summary>SKU do produto.</summary>
    public required string Sku { get; init; }

    /// <summary>Quantidade.</summary>
    public required int Quantity { get; init; }
}

/// <summary>
/// Resposta do sistema de fulfillment.
/// </summary>
public sealed record OrderResult
{
    /// <summary>Id do pedido no sistema de destino.</summary>
    public required string OrderId { get; init; }

    /// <summary>Situação atual do pedido.</summary>
    public required string Status { get; init; }

    /// <summary>Código de rastreio, quando já existe.</summary>
    public string? TrackingCode { get; init; }
}
