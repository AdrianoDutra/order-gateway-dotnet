using System.Net;
using System.Net.Http.Json;
using OrderGateway.Api.Contracts;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace OrderGateway.Tests;

public sealed class PedidoComSucessoTest : GatewayTestBase
{
    [Fact(DisplayName = "POST válido devolve 201 com o pedido do destino")]
    public async Task Post_Valido_Devolve_201()
    {
        DestinoAceita();

        var resposta = await Cliente.SendAsync(ComChave("chave-1", PedidoValido()));

        Assert.Equal(HttpStatusCode.Created, resposta.StatusCode);

        var corpo = await resposta.Content.ReadFromJsonAsync<OrderResult>();
        Assert.NotNull(corpo);
        Assert.Equal("pedido-123", corpo.OrderId);
        Assert.Equal("BR123", corpo.TrackingCode);
    }

    [Fact(DisplayName = "O gateway repassa a Idempotency-Key ao destino")]
    public async Task Repassa_Chave_Ao_Destino()
    {
        DestinoAceita();

        await Cliente.SendAsync(ComChave("chave-repasse", PedidoValido()));

        var chamada = Assert.Single(Destino.LogEntries);

        Assert.Equal("chave-repasse", chamada.RequestMessage.Headers!["Idempotency-Key"].Single());
    }

    [Fact(DisplayName = "Sem header, o gateway deriva a chave do conteúdo")]
    public async Task Sem_Header_Deriva_Chave_Do_Conteudo()
    {
        DestinoAceita();

        await Cliente.SendAsync(ComChave(null, PedidoValido()));

        var chamada = Assert.Single(Destino.LogEntries);
        var chave = chamada.RequestMessage.Headers!["Idempotency-Key"].Single();

        Assert.StartsWith("auto-", chave);
        Assert.Equal(69, chave.Length); // "auto-" + 64 hex
    }

    [Fact(DisplayName = "Mesma chave duas vezes: o destino recebe uma única chamada")]
    public async Task Mesma_Chave_Nao_Duplica_Chamada()
    {
        DestinoAceita();

        var primeira = await Cliente.SendAsync(ComChave("chave-unica", PedidoValido()));
        var segunda = await Cliente.SendAsync(ComChave("chave-unica", PedidoValido()));

        Assert.Equal(HttpStatusCode.Created, primeira.StatusCode);
        Assert.Equal(HttpStatusCode.Created, segunda.StatusCode);

        var corpoPrimeira = await primeira.Content.ReadFromJsonAsync<OrderResult>();
        var corposegunda = await segunda.Content.ReadFromJsonAsync<OrderResult>();
        Assert.Equal(corpoPrimeira!.OrderId, corposegunda!.OrderId);

        // O ponto central da idempotência: o destino foi chamado uma vez só.
        Assert.Single(Destino.LogEntries);
    }

    [Fact(DisplayName = "409 do destino conta como sucesso: o pedido já existia")]
    public async Task Destino_409_Vira_Sucesso()
    {
        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .RespondWith(Response.Create()
                .WithStatusCode(409)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new { orderId = "pedido-ja-existia", status = "duplicate" }));

        var resposta = await Cliente.SendAsync(ComChave("chave-409", PedidoValido()));

        Assert.Equal(HttpStatusCode.Created, resposta.StatusCode);

        var corpo = await resposta.Content.ReadFromJsonAsync<OrderResult>();
        Assert.Equal("pedido-ja-existia", corpo!.OrderId);
    }
}
