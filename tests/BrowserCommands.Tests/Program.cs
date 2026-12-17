using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.Services;

internal static class Program
{
    static readonly byte[] Payload = { 1 };

    static async Task Main()
    {
        foreach (Func<Task> test in new Func<Task>[] {
            LateCdpResponse, OrderedActors, TimeoutInvalidatesActor, FailedWrite, Disconnect,
            FirefoxEvaluation, FirefoxPeerClosed })
        {
            var run = test();
            if (await Task.WhenAny(run, Task.Delay(5000)) != run) throw new TimeoutException(test.Method.Name);
            await run;
            Console.WriteLine("PASS " + test.Method.Name);
        }
    }

    static void Check(bool ok)
    {
        if (!ok) throw new Exception("Assertion failed");
    }

    static async Task Throws<T>(Task task) where T : Exception
    {
        try { await task; }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    static async Task LateCdpResponse()
    {
        var c = new BrowserCommands<int>((_, token) => Task.CompletedTask, () => { },
            TimeSpan.FromMilliseconds(100), false);
        await Throws<TimeoutException>(c.SendAsync(1, Payload));
        Check(c.Count == 0 && !c.IsClosed);
        var next = c.SendAsync(2, Payload);
        Check(!c.Receive(1, new JObject()) && !next.IsCompleted);
        var reply = new JObject();
        Check(c.Receive(2, reply) && await next == reply && c.Count == 0);
        var failed = c.SendAsync(3, Payload);
        c.Receive(3, null, new CdpException("test", -1));
        await Throws<CdpException>(failed);
        Check(c.Count == 0 && !c.IsClosed);
    }

    static async Task OrderedActors()
    {
        int writes = 0;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var c = new BrowserCommands<string>((_, token) =>
        {
            if (++writes == 3) ready.SetResult(true);
            return Task.CompletedTask;
        }, () => { }, TimeSpan.FromSeconds(2), true);
        var first = c.SendAsync("a", Payload);
        var second = c.SendAsync("a", Payload);
        var other = c.SendAsync("a:b", Payload);
        Check(writes == 2);
        c.Receive("a:b", new JObject());
        await other;
        Check(!first.IsCompleted && !second.IsCompleted);
        c.Receive("a", new JObject());
        await first;
        await ready.Task;
        Check(!second.IsCompleted);
        c.Receive("a", new JObject());
        await second;
        Check(c.Count == 0);
    }

    static async Task TimeoutInvalidatesActor()
    {
        int writes = 0, closes = 0;
        var c = new BrowserCommands<string>((_, token) => { writes++; return Task.CompletedTask; },
            () => closes++, TimeSpan.FromMilliseconds(100), true);
        var first = c.SendAsync("actor", Payload);
        var queued = c.SendAsync("actor", Payload);
        await Throws<TimeoutException>(first);
        await Throws<IOException>(queued);
        Check(!c.Receive("actor", new JObject()));
        await Throws<IOException>(c.SendAsync("actor", Payload));
        Check(c.Count == 0 && writes == 1 && closes == 1);
    }

    static async Task FailedWrite()
    {
        var c = new BrowserCommands<string>((_, token) => throw new IOException("write"),
            () => { }, TimeSpan.FromSeconds(1), true);
        await Throws<IOException>(c.SendAsync("actor", Payload));
        Check(c.Count == 0 && c.IsClosed);
    }

    static async Task Disconnect()
    {
        var c = new BrowserCommands<int>((_, token) => Task.CompletedTask,
            () => { }, TimeSpan.FromSeconds(30), false);
        var one = c.SendAsync(1, Payload);
        var two = c.SendAsync(2, Payload);
        c.Close();
        await Throws<IOException>(one);
        await Throws<IOException>(two);
        Check(c.Count == 0);
    }

    static Task FirefoxPeerClosed() => WithFirefox(async (browser, stream) =>
    {
        var pending = browser.EvaluateJsAsync("1", false);
        await ReadFrame(stream);
        stream.Close();
        await Throws<IOException>(pending);
        Check(!browser.IsConnected);
    });

    static Task FirefoxEvaluation() => WithFirefox(async (browser, stream) =>
    {
        var first = browser.EvaluateJsAsync("1", false);
        var second = browser.EvaluateJsAsync("2", false);
        Check((string)(await ReadFrame(stream))["text"] == "1");
        await SendFrame(stream, "{from:'console',type:'consoleAPICall'}");
        await SendFrame(stream, "{from:'console',resultID:'one'}");
        await SendFrame(stream, "{from:'console',type:'evaluationResult',resultID:'wrong',result:9}");
        await SendFrame(stream, "{from:'console',type:'evaluationResult',resultID:'one',result:1}");
        Check((await first).Value == "1");
        Check((string)(await ReadFrame(stream))["text"] == "2");
        await SendFrame(stream, "{from:'console',type:'evaluationResult',resultID:'two',result:2}");
        await SendFrame(stream, "{from:'console',resultID:'two'}");
        Check((await second).Value == "2");
        var inline = browser.EvaluateJsAsync("3", false);
        await ReadFrame(stream);
        await SendFrame(stream, "{from:'console',result:3}");
        Check((await inline).Value == "3");
    });

    static async Task WithFirefox(Func<FirefoxRdpConnection, NetworkStream, Task> test)
    {
#if NETFRAMEWORK
        var listener = new TcpListener(IPAddress.Loopback, 0);
#else
        var listener = new TcpListener(Dns.GetHostAddresses("localhost")[0], 0);
#endif
        listener.Start();
        try
        {
            using var browser = new FirefoxRdpConnection();
            var connect = browser.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port);
            var accept = listener.AcceptTcpClientAsync();
            if (await Task.WhenAny(connect, accept) == connect) await connect;
            using var peer = await accept;
            using var stream = peer.GetStream();
            await SendFrame(stream, "{from:'root',applicationType:'browser'}");
            await ReadFrame(stream);
            await SendFrame(stream, "{from:'root',tabs:[{actor:'descriptor'}]}");
            await ReadFrame(stream);
            await SendFrame(stream, "{from:'descriptor',frame:{actor:'tab',consoleActor:'console'}}");
            await ReadFrame(stream);
            await SendFrame(stream, "{from:'tab'}");
            await connect;
            await test(browser, stream);
        }
        finally { listener.Stop(); }
    }

    static Task SendFrame(NetworkStream stream, string json)
    {
        var body = JObject.Parse(json).ToString(Formatting.None);
        var bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetByteCount(body) + ":" + body);
        return stream.WriteAsync(bytes, 0, bytes.Length);
    }

    static async Task<JObject> ReadFrame(NetworkStream stream)
    {
        var b = new byte[1];
        int size = 0;
        while (true)
        {
            if (await stream.ReadAsync(b, 0, 1) == 0) throw new EndOfStreamException();
            if (b[0] == ':') break;
            size = size * 10 + b[0] - '0';
        }
        var body = new byte[size];
        for (int i = 0; i < size;)
        {
            int n = await stream.ReadAsync(body, i, size - i);
            if (n == 0) throw new EndOfStreamException();
            i += n;
        }
        return JObject.Parse(Encoding.UTF8.GetString(body));
    }
}
