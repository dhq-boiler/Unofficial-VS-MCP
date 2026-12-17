using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VsMcp.Shared;
using VsMcp.Shared.Protocol;

namespace VsMcp.Extension.McpServer
{
    /// <summary>
    /// HTTP server that listens on a dynamic localhost port and handles MCP JSON-RPC requests.
    /// </summary>
    public class McpHttpServer : IDisposable
    {
        private readonly McpRequestRouter _router;
        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private int _port;
        private bool _disposed;
        private Task _portWrites = Task.CompletedTask;
        private readonly int _pid = Process.GetCurrentProcess().Id;

        public int Port => _port;

        public McpHttpServer(McpRequestRouter router)
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
        }

        public void Start()
        {
            _cts = new CancellationTokenSource();

            // Find an available port
            var tempListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            tempListener.Start();
            _port = ((IPEndPoint)tempListener.LocalEndpoint).Port;
            tempListener.Stop();

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://localhost:{_port}/");
            _listener.Start();

            // Write port file for discovery
            PortDiscovery.WritePort(_pid, _port);

            // Start listening loop (fire-and-forget is intentional)
            _ = Task.Run(() => ListenLoopAsync(_cts.Token));

            Debug.WriteLine($"[VsMcp] HTTP server started on port {_port}");
        }

        public void UpdateSolutionInPortFile(string slnPath)
        {
            // Independent writes could publish a previous solution after the next one opens.
            _portWrites = _portWrites.ContinueWith(_ => PortDiscovery.UpdateSolutionPath(_pid, slnPath),
                TaskScheduler.Default);
        }

        public void Stop()
        {
            _cts?.Cancel();
            _listener?.Stop();

            _portWrites = _portWrites.ContinueWith(_ => PortDiscovery.RemovePort(_pid), TaskScheduler.Default);

            Debug.WriteLine("[VsMcp] HTTP server stopped");
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    // Handle each request on its own task
                    _ = Task.Run(() => HandleRequestAsync(context), ct);
                }
                catch (HttpListenerException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VsMcp] Listener error: {ex.Message}");
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context)
        {
            try
            {
                var request = context.Request;
                var response = context.Response;

                // Health check endpoint
                if (request.HttpMethod == "GET" && request.Url.AbsolutePath == "/health")
                {
                    var healthJson = JsonConvert.SerializeObject(new
                    {
                        status = "ok",
                        server = McpConstants.ServerName,
                        version = McpConstants.ServerVersion,
                        port = _port,
                        solutionState = VsMcpPackage.SolutionState
                    });
                    await WriteResponseAsync(response, 200, healthJson);
                    return;
                }

                // MCP endpoint (POST /mcp)
                if (request.HttpMethod == "POST" && request.Url.AbsolutePath == "/mcp")
                {
                    string body;
                    using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                    {
                        body = await reader.ReadToEndAsync();
                    }

                    JsonRpcRequest rpcRequest;
                    try
                    {
                        rpcRequest = JsonConvert.DeserializeObject<JsonRpcRequest>(body);
                    }
                    catch (JsonException ex)
                    {
                        var errorResp = JsonRpcResponse.ErrorResponse(null, McpConstants.ParseError, $"Parse error: {ex.Message}");
                        await WriteResponseAsync(response, 200, JsonConvert.SerializeObject(errorResp));
                        return;
                    }

                    // 2026-07-28 §Streamable HTTP: if Mcp-Method / Mcp-Name headers are present,
                    // they MUST match the request body. Reject with HeaderMismatchError otherwise.
                    var headerMethod = request.Headers[McpConstants.HeaderMcpMethod];
                    if (!string.IsNullOrEmpty(headerMethod) && !string.Equals(headerMethod, rpcRequest.Method, StringComparison.Ordinal))
                    {
                        var mismatchResp = JsonRpcResponse.ErrorResponse(
                            rpcRequest.Id,
                            McpConstants.HeaderMismatch,
                            $"Mcp-Method header '{headerMethod}' does not match body method '{rpcRequest.Method}'.");
                        await WriteResponseAsync(response, 200, JsonConvert.SerializeObject(mismatchResp));
                        return;
                    }
                    var headerName = request.Headers[McpConstants.HeaderMcpName];
                    if (!string.IsNullOrEmpty(headerName) && rpcRequest.Method == McpConstants.MethodToolsCall)
                    {
                        var bodyName = rpcRequest.Params?.Value<string>("name");
                        if (!string.IsNullOrEmpty(bodyName) && !string.Equals(headerName, bodyName, StringComparison.Ordinal))
                        {
                            var mismatchResp = JsonRpcResponse.ErrorResponse(
                                rpcRequest.Id,
                                McpConstants.HeaderMismatch,
                                $"Mcp-Name header '{headerName}' does not match tools/call body name '{bodyName}'.");
                            await WriteResponseAsync(response, 200, JsonConvert.SerializeObject(mismatchResp));
                            return;
                        }
                    }

                    var method = rpcRequest.Method ?? "(null)";
                    McpRequestRouter.Log($"[HTTP] >>> {method} id={rpcRequest.Id} - routing start");

                    var rpcResponse = await _router.RouteAsync(rpcRequest);

                    McpRequestRouter.Log($"[HTTP] <<< {method} id={rpcRequest.Id} - routing done, response={(rpcResponse != null ? "yes" : "null")}");

                    if (rpcResponse == null)
                    {
                        // Notification - no response body needed
                        await WriteResponseAsync(response, 204, "");
                        return;
                    }

                    var jsonResponse = JsonConvert.SerializeObject(rpcResponse, new JsonSerializerSettings
                    {
                        NullValueHandling = NullValueHandling.Ignore
                    });
                    McpRequestRouter.Log($"[HTTP] <<< {method} id={rpcRequest.Id} - writing {jsonResponse.Length} bytes");
                    await WriteResponseAsync(response, 200, jsonResponse);
                    McpRequestRouter.Log($"[HTTP] <<< {method} id={rpcRequest.Id} - write complete");
                    return;
                }

                // 404 for everything else
                await WriteResponseAsync(response, 404, "{\"error\": \"Not found\"}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VsMcp] Request handling error: {ex.Message}");
                try
                {
                    await WriteResponseAsync(context.Response, 500, $"{{\"error\": \"{ex.Message}\"}}");
                }
                catch { /* best effort */ }
            }
        }

        private static async Task WriteResponseAsync(HttpListenerResponse response, int statusCode, string body)
        {
            response.StatusCode = statusCode;
            response.ContentType = "application/json";
            response.Headers.Add("Access-Control-Allow-Origin", "*");

            if (!string.IsNullOrEmpty(body))
            {
                var buffer = Encoding.UTF8.GetBytes(body);
                response.ContentLength64 = buffer.Length;
                await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            }

            response.Close();
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                Stop();
                _cts?.Dispose();
                (_listener as IDisposable)?.Dispose();
            }
        }
    }
}
