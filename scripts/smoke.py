#!/usr/bin/env python3
"""
Teste de fumaça do gateway rodando de verdade:
- sobe um destino falso (porta 9999) que conta chamadas
- sobe a API (porta 5402)
- exercita sucesso, idempotência, erro de contrato e destino fora do ar

Uso: python3 scripts/smoke.py
Sai com 0 se tudo passar.
"""
import http.server
import json
import os
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request

CHAMADAS = {"total": 0, "com_erro": 0}
MODO = {"valor": "ok"}


class DestinoFalso(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def do_POST(self):
        CHAMADAS["total"] += 1
        tamanho = int(self.headers.get("Content-Length", 0))
        self.rfile.read(tamanho)

        modo = MODO["valor"]

        if modo == "erro500":
            CHAMADAS["com_erro"] += 1
            corpo = b'{"erro":"indisponivel"}'
            self.send_response(500)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(corpo)))
            self.end_headers()
            self.wfile.write(corpo)
            return

        if modo == "recusa":
            corpo = b'{"erro":"cliente sem cadastro"}'
            self.send_response(400)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(corpo)))
            self.end_headers()
            self.wfile.write(corpo)
            return

        corpo = json.dumps(
            {"orderId": "pedido-real-1", "status": "accepted", "trackingCode": "BR123"}
        ).encode()
        self.send_response(201)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(corpo)))
        self.end_headers()
        self.wfile.write(corpo)

    def log_message(self, *args):
        pass


def esperar(porta, segundos=40):
    limite = time.time() + segundos
    while time.time() < limite:
        try:
            with socket.create_connection(("127.0.0.1", porta), timeout=1):
                return True
        except OSError:
            time.sleep(0.3)
    return False


def post(pedido, chave=None):
    dados = json.dumps(pedido).encode()
    requisicao = urllib.request.Request(
        "http://127.0.0.1:5402/api/orders",
        data=dados,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    if chave:
        requisicao.add_header("Idempotency-Key", chave)
    try:
        with urllib.request.urlopen(requisicao, timeout=30) as resposta:
            return resposta.status, resposta.read().decode()
    except urllib.error.HTTPError as erro:
        return erro.code, erro.read().decode()


def main():
    falhas = []

    def checar(nome, condicao, detalhe=""):
        print(("  ok   " if condicao else "  FALHA") + f"  {nome} {detalhe}")
        if not condicao:
            falhas.append(nome)

    destino = http.server.ThreadingHTTPServer(("127.0.0.1", 9999), DestinoFalso)
    threading.Thread(target=destino.serve_forever, daemon=True).start()

    api = subprocess.Popen(
        [
            "dotnet",
            "run",
            "--no-build",
            "--no-launch-profile",
            "--project",
            "src/OrderGateway.Api",
        ],
        cwd=os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
        env={
            **os.environ,
            "Fulfillment__BaseUrl": "http://127.0.0.1:9999",
            "ASPNETCORE_URLS": "http://127.0.0.1:5402",
            "ASPNETCORE_ENVIRONMENT": "Development",
        },
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )

    try:
        if not esperar(5402):
            print("A API não subiu.")
            return 1

        pedido = {
            "customerId": "cliente-1",
            "totalCents": 12990,
            "items": [{"sku": "SKU-1", "quantity": 2}],
        }

        print("1) POST válido")
        status, corpo = post(pedido, "smoke-1")
        checar("devolve 201", status == 201, f"(status={status})")
        checar("devolve o pedido do destino", "pedido-real-1" in corpo, corpo[:80])
        checar("destino chamado 1 vez", CHAMADAS["total"] == 1, f"({CHAMADAS['total']})")

        print("2) Reenvio com a mesma chave")
        status, corpo = post(pedido, "smoke-1")
        checar("devolve 201 de novo", status == 201, f"(status={status})")
        checar(
            "NÃO chama o destino outra vez",
            CHAMADAS["total"] == 1,
            f"({CHAMADAS['total']})",
        )

        print("3) Mesma chave, corpo diferente")
        outro = dict(pedido, customerId="cliente-2")
        status, _ = post(outro, "smoke-1")
        checar("devolve 409", status == 409, f"(status={status})")
        checar("destino segue com 1 chamada", CHAMADAS["total"] == 1, f"({CHAMADAS['total']})")

        print("4) Destino recusa (400)")
        MODO["valor"] = "recusa"
        status, corpo = post(pedido, "smoke-2")
        checar("devolve 400", status == 400, f"(status={status})")
        checar("repassa o motivo", "sem cadastro" in corpo, corpo[:80])

        print("5) Destino fora do ar (500 persistente)")
        MODO["valor"] = "erro500"
        antes = CHAMADAS["total"]
        status, _ = post(pedido, "smoke-3")
        tentativas = CHAMADAS["total"] - antes
        checar("devolve 503", status == 503, f"(status={status})")
        # 1 tentativa + até 3 retries. Uma das tentativas pode falhar no transporte
        # (conexão reusada que o servidor fechou) e não chegar a ser contada aqui.
        checar(
            "tentou até 4 vezes (1 + 3 retries)",
            3 <= tentativas <= 4,
            f"({tentativas} chegaram ao destino)",
        )

        print("6) Circuit breaker aberto: próxima chamada falha rápido, sem tocar o destino")
        antes = CHAMADAS["total"]
        status, _ = post(pedido, "smoke-4")
        checar("devolve 503", status == 503, f"(status={status})")
        checar(
            "NÃO chama o destino (circuito aberto)",
            CHAMADAS["total"] == antes,
            f"(chamadas: {CHAMADAS['total'] - antes})",
        )

        print("7) Depois do BreakDuration (15s), o circuito fecha e o pedido passa")
        MODO["valor"] = "ok"
        time.sleep(17)
        status, corpo = post(pedido, "smoke-3")
        checar("devolve 201 (chave foi liberada)", status == 201, f"(status={status})")
        checar("pedido passou de verdade", "pedido-real-1" in corpo, corpo[:60])

    finally:
        api.terminate()
        api.wait(timeout=20)
        destino.shutdown()

    print()
    if falhas:
        print(f"{len(falhas)} verificação(ões) falharam: {', '.join(falhas)}")
        return 1

    print("Todas as verificações passaram.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
