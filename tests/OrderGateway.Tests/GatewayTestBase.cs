using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OrderGateway.Api.Contracts;
using OrderGateway.Api.Integration;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace OrderGateway.Tests;

/// <summary>
/// Sobe a aplicação inteira (WebApplicationFactory) e aponta o cliente de
/// fulfillment para um servidor WireMock. O caminho testado é o real:
/// HTTP entra, controller roda, HttpClient sai e fala com um servidor de verdade.
/// </summary>
public abstract class GatewayTestBase : IAsyncLifetime
{
    protected WireMockServer Destino { get; private set; } = default!;
    protected WebApplicationFactory<Program> Fabrica { get; private set; } = default!;
    protected HttpClient Cliente { get; private set; } = default!;

    public Task InitializeAsync()
    {
        Destino = WireMockServer.Start();

        Fabrica = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(construcao =>
            {
                construcao.UseSetting("Fulfillment:BaseUrl", Destino.Url!);
            });

        Cliente = Fabrica.CreateClient();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Cliente.Dispose();
        Fabrica.Dispose();
        Destino.Stop();
        Destino.Dispose();
        return Task.CompletedTask;
    }

    protected static OrderRequest PedidoValido(string cliente = "cliente-1") => new()
    {
        CustomerId = cliente,
        TotalCents = 12_990,
        Items = [new OrderItem { Sku = "SKU-1", Quantity = 2 }]
    };

    protected void DestinoAceita(string orderId = "pedido-123")
    {
        Destino
            .Given(Request.Create().WithPath("/orders").UsingMethod("POST"))
            .RespondWith(Response.Create()
                .WithStatusCode(201)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    orderId,
                    status = "accepted",
                    trackingCode = "BR123"
                }));
    }

    protected static HttpRequestMessage ComChave(string? chave, OrderRequest pedido)
    {
        var requisicao = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(pedido)
        };

        if (chave is not null)
        {
            requisicao.Headers.TryAddWithoutValidation("Idempotency-Key", chave);
        }

        return requisicao;
    }
}
