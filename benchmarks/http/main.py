import http.client
import http.server
import sys
import threading
import urllib.parse


class Hello(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    disable_nagle_algorithm = True

    def do_GET(self):
        query = urllib.parse.parse_qs(urllib.parse.urlsplit(self.path).query)
        body = ("Hello, " + query["name"][0]).encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


requests = int(sys.argv[1])
server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Hello)
server.daemon_threads = True
threading.Thread(target=server.serve_forever, daemon=True).start()
totals = [0] * 8


def ask(number):
    connection = http.client.HTTPConnection("127.0.0.1", server.server_port)
    for _ in range(requests):
        connection.request("GET", f"/hello?name=c{number}")
        totals[number] += len(connection.getresponse().read())
    connection.close()


threads = [threading.Thread(target=ask, args=(i,)) for i in range(8)]
for thread in threads:
    thread.start()
for thread in threads:
    thread.join()
print(sum(totals))
