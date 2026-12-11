using System.Net;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace OrderGateway.Tests;

public sealed class FalhaDoDestinoTest : GatewayTestBase
{
    [Fact(DisplayName = "400 do destino vira 400 no cliente, sem retry")]
    public async Task Destino_400_Nao_Tenta_De_Novo()
    {
        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .RespondWith(Response.Create()
                .WithStatusCode(400)
                .WithBody("{\"erro\":\"cliente sem cadastro\"}"));

        var resposta = await Cliente.SendAsync(ComChave("chave-400", PedidoValido()));

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);

        // Erro de contrato não muda ao repetir: uma chamada só.
        Assert.Single(Destino.LogEntries);
    }

    [Fact(DisplayName = "422 do destino vira 400 no cliente")]
    public async Task Destino_422_Vira_400()
    {
        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .RespondWith(Response.Create().WithStatusCode(422).WithBody("SKU inválido"));

        var resposta = await Cliente.SendAsync(ComChave("chave-422", PedidoValido()));

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
    }

    [Fact(DisplayName = "500 persistente: tenta de novo e devolve 503 com Retry-After")]
    public async Task Destino_500_Esgota_Tentativas_E_Vira_503()
    {
        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .RespondWith(Response.Create().WithStatusCode(500).WithBody("boom"));

        var resposta = await Cliente.SendAsync(ComChave("chave-500", PedidoValido()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resposta.StatusCode);
        Assert.True(resposta.Headers.Contains("Retry-After"));

        // Mais de uma tentativa: o retry aconteceu de fato.
        Assert.True(Destino.LogEntries.Count() > 1);
    }

    [Fact(DisplayName = "Falha transitória é superada pelo retry")]
    public async Task Falha_Transitoria_E_Superada_Pelo_Retry()
    {
        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .InScenario("instavel")
            .WillSetStateTo("segunda")
            .RespondWith(Response.Create().WithStatusCode(503));

        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .InScenario("instavel")
            .WhenStateIs("segunda")
            .RespondWith(Response.Create()
                .WithStatusCode(201)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new { orderId = "pedido-recuperado", status = "accepted" }));

        var resposta = await Cliente.SendAsync(ComChave("chave-retry", PedidoValido()));

        Assert.Equal(HttpStatusCode.Created, resposta.StatusCode);
        Assert.Equal(2, Destino.LogEntries.Count());
    }

    [Fact(DisplayName = "Falha esgotada libera a chave: o cliente consegue reenviar")]
    public async Task Falha_Libera_A_Chave_Para_Nova_Tentativa()
    {
        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .RespondWith(Response.Create().WithStatusCode(500));

        var primeira = await Cliente.SendAsync(ComChave("chave-recuperavel", PedidoValido()));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, primeira.StatusCode);

        // Agora o destino volta.
        Destino.Reset();
        DestinoAceita("pedido-depois-da-falha");

        var segunda = await Cliente.SendAsync(ComChave("chave-recuperavel", PedidoValido()));

        // Se a chave tivesse ficado presa, esta resposta seria 409, não 201.
        Assert.Equal(HttpStatusCode.Created, segunda.StatusCode);
    }
}
