using System.Net;
using OrderGateway.Api.Idempotency;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace OrderGateway.Tests;

public sealed class IdempotenciaTest : GatewayTestBase
{
    [Fact(DisplayName = "Mesma chave com corpo diferente devolve 409 e não chama o destino")]
    public async Task Chave_Reutilizada_Com_Outro_Corpo_Devolve_409()
    {
        DestinoAceita();

        var primeira = await Cliente.SendAsync(ComChave("chave-fixa", PedidoValido("cliente-A")));
        Assert.Equal(HttpStatusCode.Created, primeira.StatusCode);

        var outroPedido = PedidoValido("cliente-B");
        var segunda = await Cliente.SendAsync(ComChave("chave-fixa", outroPedido));

        Assert.Equal(HttpStatusCode.Conflict, segunda.StatusCode);

        // O segundo corpo nunca chegou ao destino.
        Assert.Single(Destino.LogEntries);
    }

    [Fact(DisplayName = "Chaves diferentes do mesmo corpo geram dois pedidos")]
    public async Task Chaves_Diferentes_Criam_Dois_Pedidos()
    {
        DestinoAceita();

        await Cliente.SendAsync(ComChave("chave-a", PedidoValido()));
        await Cliente.SendAsync(ComChave("chave-b", PedidoValido()));

        Assert.Equal(2, Destino.LogEntries.Count());
    }

    [Fact(DisplayName = "Sem header, dois envios idênticos contam como um pedido")]
    public async Task Sem_Header_Corpo_Identico_E_Um_Pedido()
    {
        DestinoAceita();

        await Cliente.SendAsync(ComChave(null, PedidoValido()));
        await Cliente.SendAsync(ComChave(null, PedidoValido()));

        Assert.Single(Destino.LogEntries);
    }

    [Fact(DisplayName = "Sem header, corpos diferentes contam como pedidos diferentes")]
    public async Task Sem_Header_Corpos_Diferentes_Sao_Dois_Pedidos()
    {
        DestinoAceita();

        await Cliente.SendAsync(ComChave(null, PedidoValido("cliente-A")));
        await Cliente.SendAsync(ComChave(null, PedidoValido("cliente-B")));

        Assert.Equal(2, Destino.LogEntries.Count());
    }
}

/// <summary>
/// Testes diretos do store, com relógio controlado. Aqui interessa o
/// comportamento da reserva, não o HTTP.
/// </summary>
public sealed class IdempotencyStoreTest
{
    private sealed class RelogioFalso : TimeProvider
    {
        public DateTimeOffset Agora { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Agora;
    }

    [Fact(DisplayName = "Reserva da chave nova é exclusiva: a segunda tentativa vê 'em andamento'")]
    public async Task Reserva_E_Exclusiva()
    {
        var store = new InMemoryIdempotencyStore(TimeSpan.FromHours(1), TimeProvider.System);

        var primeira = await store.TryReserveAsync("k1", "assinatura", default);
        var segunda = await store.TryReserveAsync("k1", "assinatura", default);

        Assert.Equal(ReservaEstado.Reservada, primeira.Estado);
        Assert.Equal(ReservaEstado.EmAndamento, segunda.Estado);
    }

    [Fact(DisplayName = "Chave concluída devolve a resposta guardada")]
    public async Task Chave_Concluida_Devolve_Resposta()
    {
        var store = new InMemoryIdempotencyStore(TimeSpan.FromHours(1), TimeProvider.System);

        await store.TryReserveAsync("k2", "assinatura", default);
        await store.CompleteAsync("k2", 201, new { orderId = "x" }, default);

        var reserva = await store.TryReserveAsync("k2", "assinatura", default);

        Assert.Equal(ReservaEstado.JaConcluida, reserva.Estado);
        Assert.Equal(201, reserva.StatusGravado);
        Assert.NotNull(reserva.CorpoGravado);
    }

    [Fact(DisplayName = "Chave liberada pode ser reservada de novo")]
    public async Task Release_Libera_A_Chave()
    {
        var store = new InMemoryIdempotencyStore(TimeSpan.FromHours(1), TimeProvider.System);

        await store.TryReserveAsync("k3", "assinatura", default);
        await store.ReleaseAsync("k3", default);

        var reserva = await store.TryReserveAsync("k3", "assinatura", default);

        Assert.Equal(ReservaEstado.Reservada, reserva.Estado);
    }

    [Fact(DisplayName = "Chave expirada sai do store e pode ser reutilizada")]
    public async Task Chave_Expirada_E_Descartada()
    {
        var relogio = new RelogioFalso();
        var store = new InMemoryIdempotencyStore(TimeSpan.FromMinutes(30), relogio);

        await store.TryReserveAsync("k4", "assinatura", default);

        relogio.Agora = relogio.Agora.AddMinutes(31);

        var reserva = await store.TryReserveAsync("k4", "assinatura", default);

        Assert.Equal(ReservaEstado.Reservada, reserva.Estado);
    }

    [Fact(DisplayName = "Chave diferente com o mesmo corpo é aceita (chave é do cliente)")]
    public async Task Chave_Diferente_Mesmo_Corpo_E_Aceita()
    {
        var store = new InMemoryIdempotencyStore(TimeSpan.FromHours(1), TimeProvider.System);

        var primeira = await store.TryReserveAsync("k5", "mesma-assinatura", default);
        var segunda = await store.TryReserveAsync("k6", "mesma-assinatura", default);

        Assert.Equal(ReservaEstado.Reservada, primeira.Estado);
        Assert.Equal(ReservaEstado.Reservada, segunda.Estado);
    }
}
