using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrderGateway.Api.Contracts;

namespace OrderGateway.Api.Idempotency;

/// <summary>
/// Utilitários para derivar e comparar chaves de idempotência.
/// </summary>
public static class IdempotencyKey
{
    private static readonly JsonSerializerOptions OpcoesDeSerializacao = new()
    {
        WriteIndented = false
    };

    /// <summary>
    /// Deriva a chave a partir do conteúdo do pedido.
    ///
    /// Usado quando o cliente não manda o header. A propriedade que importa:
    /// o mesmo corpo sempre produz a mesma chave, e corpos diferentes produzem
    /// chaves diferentes.
    /// </summary>
    public static string FromContent(OrderRequest order)
    {
        var json = JsonSerializer.Serialize(order, OpcoesDeSerializacao);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return "auto-" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Assinatura do corpo, para detectar reuso de chave com conteúdo diferente.
    /// Não é a mesma coisa que a chave: a chave é escolhida pelo cliente
    /// (ou derivada), a assinatura é sempre derivada do corpo.
    /// </summary>
    public static string Fingerprint(OrderRequest order)
    {
        var json = JsonSerializer.Serialize(order, OpcoesDeSerializacao);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
