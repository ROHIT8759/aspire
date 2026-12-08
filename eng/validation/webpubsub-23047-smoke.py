import base64
import concurrent.futures
import http.client
import json
import os
import pathlib
import re
import ssl
import subprocess
import sys
import textwrap
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

source = pathlib.Path(sys.argv[1]).read_text(encoding="utf-8")
work = pathlib.Path(os.environ["RUNNER_TEMP"]) / "callback-smoke"
work.mkdir()
fixture = work / "Callback"
subprocess.run(["dotnet", "new", "web", "-n", "Callback", "--no-restore"], cwd=work, check=True)
generated_source = source.split('File.WriteAllText(Path.Combine(projectDir, "Callback", "Program.cs"), $$"""\n', 1)[1].split('                """);', 1)[0]
marker = "offline-callback-marker"
probe_token = "offline-probe-token"
(fixture / "Program.cs").write_text(textwrap.dedent(generated_source).replace("{{marker}}", marker).replace("{{probeToken}}", probe_token), encoding="utf-8")
for name, version in re.findall(r"dotnet add Callback/Callback.csproj package (\S+) --version ([\d.]+)", source):
    subprocess.run(["dotnet", "add", "package", name, "--version", version], cwd=fixture, check=True)
subprocess.run(["dotnet", "build"], cwd=fixture, check=True)

def request(method, path, headers=None, body=None):
    connection = http.client.HTTPConnection("127.0.0.1", 8410, timeout=25)
    try:
        connection.request(method, path, body=body, headers=headers or {})
        response = connection.getresponse()
        return response.status, dict(response.getheaders()), response.read().decode()
    finally:
        connection.close()

certificate, key = work / "certificate.pem", work / "key.pem"
subprocess.run([
    "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
    "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost",
    "-out", str(certificate), "-keyout", str(key),
], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

wrong_event_checked = threading.Event()
allow_matching_event = threading.Event()
service_errors = []
service_identity_header = "fixture-identity-header"
client_access_token = "offline-client-access-token"
managed_identity_token = "offline-managed-identity-token"
current_user = None
token_attempts = 0

class FixtureServer(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def send_json(self, code, payload):
        body = json.dumps(payload).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        global current_user, token_attempts
        target = urlsplit(self.path)
        if target.path != "/api/hubs/chat/:generateToken" or self.headers.get("Authorization") != f"Bearer {managed_identity_token}":
            self.send_json(400, {"error": {"message": "Unexpected client token request"}})
            return
        user_id = parse_qs(target.query)["userId"][0]
        if not user_id.startswith("callback-"):
            self.send_json(400, {"error": {"message": "Missing unique callback correlation"}})
            return
        token_attempts += 1
        if token_attempts == 1:
            self.send_json(403, {"error": {"message": "Simulated role propagation delay"}})
            return
        current_user = user_id
        self.send_json(200, {"token": client_access_token})

    def do_GET(self):
        target = urlsplit(self.path)
        if target.path == "/identity":
            if self.headers.get("X-IDENTITY-HEADER") != service_identity_header:
                self.send_json(400, {"error": "Missing managed identity header"})
                return
            self.send_json(200, {
                "access_token": managed_identity_token,
                "expires_on": str(int(time.time()) + 3600),
                "resource": parse_qs(target.query)["resource"][0],
                "token_type": "Bearer",
            })
            return

        if target.path != "/client/hubs/chat" or parse_qs(target.query).get("access_token") != [client_access_token] or not current_user:
            self.send_json(400, {"error": "Unexpected WebSocket target"})
            return

        # RFC 6455 section 4.2.2 requires this accept value for an HTTP WebSocket upgrade.
        import hashlib
        value = self.headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
        self.send_response(101)
        self.send_header("Upgrade", "websocket")
        self.send_header("Connection", "Upgrade")
        self.send_header("Sec-WebSocket-Accept", base64.b64encode(hashlib.sha1(value.encode()).digest()).decode())
        self.end_headers()
        self.wfile.flush()

        try:
            status, headers, _ = request("OPTIONS", "/callbacks/chat/validate?source=deployment", {"WebHook-Request-Origin": "localhost"})
            assert status == 200 and headers.get("WebHook-Allowed-Origin") == "localhost"
            assert request("OPTIONS", "/callbacks/chat/validate", {"WebHook-Request-Origin": "wrong.example"})[0] == 400
            event_headers = {"ce-type": "azure.webpubsub.sys.connected", "ce-userId": "wrong-user", "Content-Type": "application/json"}
            assert request("POST", "/callbacks/chat/connected?source=deployment", event_headers, "{}")[0] == 400
            wrong_event_checked.set()
            assert allow_matching_event.wait(10)
            event_headers["ce-userId"] = current_user
            assert request("POST", "/callbacks/chat/connected?source=deployment", event_headers, "{}")[0] == 200
        except BaseException as error:
            service_errors.append(error)
            wrong_event_checked.set()
        finally:
            self.close_connection = True

identity = ThreadingHTTPServer(("127.0.0.1", 8411), FixtureServer)
service = ThreadingHTTPServer(("127.0.0.1", 8412), FixtureServer)
ssl_context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ssl_context.load_cert_chain(certificate, key)
service.socket = ssl_context.wrap_socket(service.socket, server_side=True)
for server in (identity, service):
    threading.Thread(target=server.serve_forever, daemon=True).start()

app_log = work / "callback.log"
with app_log.open("w", encoding="utf-8") as log:
    app = subprocess.Popen(["dotnet", "run", "--no-build", "--no-launch-profile"], cwd=fixture, stdout=log, stderr=subprocess.STDOUT, env={
        **os.environ,
        "ASPNETCORE_URLS": "http://127.0.0.1:8410",
        "AZURE_CLIENT_ID": "11111111-2222-3333-4444-555555555555",
        "IDENTITY_ENDPOINT": "http://127.0.0.1:8411/identity",
        "IDENTITY_HEADER": service_identity_header,
        "PUBSUB_ENDPOINT": "https://localhost:8412",
        "SSL_CERT_FILE": str(certificate),
    })
    try:
        for _ in range(50):
            try:
                if request("GET", "/deployment-marker")[2] == marker:
                    break
            except OSError:
                pass
            time.sleep(0.2)
        else:
            raise RuntimeError("Callback fixture did not start")

        assert request("POST", "/verify-callback")[0] == 401
        with concurrent.futures.ThreadPoolExecutor(max_workers=1) as executor:
            pending = executor.submit(request, "POST", "/verify-callback", {"Authorization": f"Bearer {probe_token}"})
            assert wrong_event_checked.wait(18), "The fixture did not reach the WebSocket callback"
            assert not service_errors, service_errors
            assert not pending.done(), "The probe completed before the correlated callback"
            allow_matching_event.set()
            status, _, content = pending.result(timeout=10)
            assert status == 200 and content == marker, (status, content)
            assert token_attempts == 2
        assert not service_errors, service_errors
        print("Verified protected probe, role retry, OPTIONS origin, WebSocket upgrade, wrong-user rejection, and correlated callback delivery.")
    except BaseException:
        log.flush()
        print(app_log.read_text(encoding="utf-8"))
        raise
    finally:
        app.terminate()
        app.wait(timeout=10)
