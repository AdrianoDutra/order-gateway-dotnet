namespace OrderGateway.Api.Idempotency;

/// <summary>
/// O que aconteceu ao tentar reservar uma chave de idempotência.
/// </summary>
public enum ReservaEstado
{
    /// <summary>A chave foi reservada por esta requisição; ela pode seguir.</summary>
    Reservada,

    /// <summary>A chave já foi concluída antes; existe uma resposta guardada.</summary>
    JaConcluida,

    /// <summary>A chave está em uso por outra requisição neste momento.</summary>
    EmAndamento,

    /// <summary>A chave existe, mas foi usada com um corpo diferente.</summary>
    ChaveReutilizadaComOutroConteudo
}

/// <summary>
/// Resultado de <see cref="IIdempotencyStore.TryReserveAsync"/>.
/// </summary>
public sealed record ReservaResultado(
    ReservaEstado Estado,
    int? StatusGravado = null,
    object? CorpoGravado = null);

/// <summary>
/// Guarda as chaves de idempotência e as respostas já entregues.
///
/// A implementação deste projeto é em memória, o que serve para um processo único
/// e é explicitamente limitado: reiniciar a aplicação perde as chaves, e duas
/// instâncias atrás de um load balancer não compartilham nada. Em produção, a
/// mesma interface vai para Redis ou para a tabela do banco, com a operação de
/// reserva sendo atômica (SET NX no Redis, INSERT com chave única no banco).
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>Tenta reservar a chave para esta requisição.</summary>
    /// <param name="chave">Chave de idempotência.</param>
    /// <param name="assinatura">Assinatura do corpo, para detectar reuso indevido.</param>
    /// <param name="cancellationToken">Cancelamento.</param>
    Task<ReservaResultado> TryReserveAsync(
        string chave,
        string assinatura,
        CancellationToken cancellationToken);

    /// <summary>Guarda a resposta para que um reenvio receba a mesma coisa.</summary>
    Task CompleteAsync(
        string chave,
        int status,
        object? corpo,
        CancellationToken cancellationToken);

    /// <summary>Libera a chave quando o envio falhou e o cliente pode tentar de novo.</summary>
    Task ReleaseAsync(string chave, CancellationToken cancellationToken);
}
