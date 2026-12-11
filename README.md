# Order Gateway API

Gateway de integração entre um cliente e um sistema de **fulfillment** (terceiro que aceita pedidos), em ASP.NET Core 8.

O problema que ele resolve: quem chama um serviço de terceiro precisa lidar com o que dá errado — o destino cai, responde devagar, aceita duas vezes o mesmo pedido, ou devolve um erro que ninguém sabe se deve ser repetido. Este projeto trata cada um desses casos de forma explícita, e cada decisão tem teste.

## O que ele faz

| Situação | O que o gateway faz | Status ao cliente |
|---|---|---|
| Pedido aceito | repassa e devolve o pedido criado | `201` |
| Reenvio com a mesma `Idempotency-Key` | devolve a resposta guardada, **sem chamar o destino** | `201` |
| Mesma chave com corpo diferente | recusa: a chave é de um pedido, não de outro | `409` |
| Mesma chave em paralelo | recusa em vez de enfileirar sem prazo | `409` |
| Destino recusa o pedido (`400`/`422`) | **não** repete — repetir não muda o resultado | `400` |
| Destino devolve `5xx`/`429` | repete com backoff exponencial + jitter | — |
| Falha persiste | abre o circuito e para de bater no destino | `503` + `Retry-After` |
| Destino devolve `409` | trata como sucesso: o pedido já existia | `201` |

## Fluxo

```
cliente -> OrdersController -> IIdempotencyStore (reserva a chave)
                                    |
                                    v
                            IFulfillmentClient
                                    |
                          HttpClient + pipeline
                     (retry -> circuit breaker -> timeout)
                                    |
                                    v
                          sistema de fulfillment
```

A camada de resiliência fica no `HttpClient`, não no cliente HTTP: retry, circuit breaker e timeout são política de transporte, e misturá-los com tradução de contrato é o que transforma esse tipo de código num emaranhado.

## Endpoint

`POST /api/orders`

```bash
curl -X POST http://localhost:5000/api/orders \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: 3f2a1c9e-2b1d-4c7a-9e7b-1a2b3c4d5e6f" \
  -d '{
    "customerId": "cliente-1",
    "totalCents": 12990,
    "items": [{ "sku": "SKU-1", "quantity": 2 }]
  }'
```

O contrato completo está em [`docs/openapi.json`](docs/openapi.json), gerado do app rodando.

## Como rodar

```bash
export Fulfillment__BaseUrl="https://api.do-cliente.com/v1"
dotnet run --project src/OrderGateway.Api
```

Swagger em `http://localhost:5000`.

## Testes

```bash
dotnet test              # 19 testes, todos passando
python3 scripts/smoke.py # 14 verificações contra a API rodando de verdade
```

**19 testes automatizados**, em dois níveis:

- **Integração** (`GatewayTestBase`): a aplicação inteira sobe com `WebApplicationFactory` e o destino é um servidor **WireMock** de verdade. O caminho testado é o real: HTTP entra, controller roda, `HttpClient` sai e conversa com um servidor. 14 testes cobrem sucesso, idempotência, `409`, `400`/`422`, `500` com retry, falha transitória recuperada e liberação de chave.
- **Unitário** (`IdempotencyStoreTest`): o store de idempotência com relógio controlado — reserva exclusiva, chave concluída, liberação e expiração.

**O smoke test** (`scripts/smoke.py`) sobe a API e um destino falso em Python, e exercita o comportamento de rede de ponta a ponta: conta as chamadas que realmente chegaram ao destino, verifica que a idempotência evita a duplicata, e que o circuit breaker abre e volta a fechar depois do `BreakDuration`.

Foi esse teste que encontrou o bug mais importante do projeto: a exceção do pipeline de retry escapava do cliente HTTP quando as tentativas se esgotavam, e o cliente recebia `500` (culpa do gateway) em vez de `503` (tente de novo). Os testes de integração passavam, porque o WireMock devolvia respostas HTTP normais e nunca disparava a exceção.

## Decisões técnicas

**Idempotência na borda, não no destino.** O gateway reserva a chave antes de chamar o destino, guarda a resposta e libera a chave quando a falha é de infraestrutura. O destino também recebe a `Idempotency-Key` no header, como segunda camada — mas o cliente não depende da boa vontade do terceiro para não duplicar pedido.

**Sem header, a chave é derivada do conteúdo.** Isso protege o caso mais comum de duplicata: o usuário clica duas vezes e o cliente HTTP reenvia sem chave. Dois corpos idênticos do mesmo cliente contam como um pedido. O custo está assumido: dois pedidos legítimos e idênticos no mesmo dia contam como um só — por isso o header explícito é o caminho recomendado, e o README diz isso.

**`409` do destino é sucesso.** Se o destino responde `409` para uma chave já usada, o pedido existe. Devolver erro faria o cliente reenviar para sempre um pedido que já está registrado.

**`400`/`422` não entram no retry.** Repetir um pedido que o destino considerou inválido gasta tempo e não muda nada. Só `5xx`, `408` e `429` são considerados transitórios.

**Circuit breaker com `MinimumThroughput: 5`.** Abrir o circuito na primeira falha puniria um blip de rede; abrir só depois de 5 falhas numa janela de 30s evita que um destino fora do ar receba a carga inteira multiplicada pelos retries.

**Rate limit na borda.** 100 requisições por 10 segundos, com fila de 20. É o padrão que evita que um pico de clientes vire um pico três vezes maior no destino, por causa dos retries.

## Limitações — o que este projeto não resolve

- **A idempotência é em memória.** Reiniciar a aplicação perde as chaves, e duas instâncias atrás de um load balancer não compartilham nada. A interface `IIdempotencyStore` existe justamente para trocar por Redis (`SET NX`) ou pela tabela do banco (`INSERT` com chave única), que é o que um serviço real precisa. Aqui o limite é explícito, não escondido.
- **Não há autenticação.** O gateway repassa pedidos sem validar quem chamou.
- **Sem observabilidade de verdade.** Há log de warning na falha, mas não há métrica de retry nem tracing distribuído.
- **O `Idempotency-Key` não é validado** como formato: qualquer string é aceita. Um serviço exposto deveria limitar tamanho e alfabeto.

## Por que C# e não WSO2

O plano previa um projeto de integração com WSO2/API Gateway. WSO2 é um servidor Java que não roda neste ambiente de desenvolvimento — publicar um repositório que nunca foi executado seria justamente o que combinamos de não fazer. Aqui os padrões que aparecem numa entrevista de integração (idempotência, retry, circuit breaker, tradução de erro, contrato OpenAPI) estão em código executável e testado, e a noção de API Gateway — políticas, mediação, throttling — aparece na prática, implementada em vez de descrita.

## Licença

MIT — veja [LICENSE](LICENSE).
