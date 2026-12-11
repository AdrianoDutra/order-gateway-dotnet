using System.Collections.Concurrent;

namespace OrderGateway.Api.Idempotency;

/// <summary>
/// Implementação em memória, com expiração.
///
/// Serve para um processo único. As limitações estão documentadas no README:
/// não sobrevive a reinício e não é compartilhada entre instâncias.
/// </summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private sealed class Registro
    {
        public required string Assinatura { get; init; }
        public DateTimeOffset CriadoEm { get; init; }
        public bool Concluido { get; set; }
        public int? Status { get; set; }
        public object? Corpo { get; set; }
    }

    private readonly ConcurrentDictionary<string, Registro> _registros = new(StringComparer.Ordinal);
    private readonly TimeSpan _validade;
    private readonly TimeProvider _tempo;

    public InMemoryIdempotencyStore(TimeSpan validade, TimeProvider tempo)
    {
        _validade = validade;
        _tempo = tempo;
    }

    public Task<ReservaResultado> TryReserveAsync(
        string chave,
        string assinatura,
        CancellationToken cancellationToken)
    {
        LimparExpirados();

        while (true)
        {
            if (_registros.TryGetValue(chave, out var existente))
            {
                if (!string.Equals(existente.Assinatura, assinatura, StringComparison.Ordinal))
                {
                    return Task.FromResult(new ReservaResultado(ReservaEstado.ChaveReutilizadaComOutroConteudo));
                }

                if (existente.Concluido)
                {
                    return Task.FromResult(new ReservaResultado(
                        ReservaEstado.JaConcluida,
                        existente.Status,
                        existente.Corpo));
                }

                return Task.FromResult(new ReservaResultado(ReservaEstado.EmAndamento));
            }

            var novo = new Registro
            {
                Assinatura = assinatura,
                CriadoEm = _tempo.GetUtcNow()
            };

            // TryAdd é atômico: se outra thread reservou a mesma chave entre o
            // TryGetValue e aqui, o laço repete e agora encontra o registro dela.
            if (_registros.TryAdd(chave, novo))
            {
                return Task.FromResult(new ReservaResultado(ReservaEstado.Reservada));
            }
        }
    }

    public Task CompleteAsync(
        string chave,
        int status,
        object? corpo,
        CancellationToken cancellationToken)
    {
        if (_registros.TryGetValue(chave, out var registro))
        {
            registro.Concluido = true;
            registro.Status = status;
            registro.Corpo = corpo;
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(string chave, CancellationToken cancellationToken)
    {
        _registros.TryRemove(chave, out _);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Remove chaves expiradas. Sem isso, a memória cresceria sem limite num
    /// processo que roda por semanas.
    /// </summary>
    private void LimparExpirados()
    {
        var limite = _tempo.GetUtcNow() - _validade;

        foreach (var (chave, registro) in _registros)
        {
            if (registro.CriadoEm < limite)
            {
                _registros.TryRemove(chave, out _);
            }
        }
    }
}
