using System.Net;
using System.Net.Sockets;

int requests = int.Parse(args[0]);
var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
int port = ((IPEndPoint)probe.LocalEndpoint).Port;
probe.Stop();
var server = new HttpListener();
server.Prefixes.Add($"http://127.0.0.1:{port}/");
server.Start();
_ = Task.Run(async () =>
{
    while (server.IsListening)
    {
        var context = await server.GetContextAsync();
        _ = Task.Run(() =>
        {
            byte[] body = System.Text.Encoding.UTF8.GetBytes("Hello, " + context.Request.QueryString["name"]);
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength64 = body.Length;
            context.Response.OutputStream.Write(body);
            context.Response.Close();
        });
    }
});
using var client = new HttpClient();
long total = 0;
await Task.WhenAll(Enumerable.Range(0, 8).Select(number => Task.Run(async () =>
{
    for (int i = 0; i < requests; i++)
        Interlocked.Add(ref total, (await client.GetStringAsync($"http://127.0.0.1:{port}/hello?name=c{number}")).Length);
})));
Console.WriteLine(total);
Environment.Exit(0);
