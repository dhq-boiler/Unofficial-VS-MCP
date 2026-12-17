using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VsMcp.Uia;
using VsMcp.Shared.Protocol;

namespace VsMcp.Extension.Tools;

public static partial class UiTools
{
    private static UiaWorker _worker;
    private static int _inputGeneration;

    internal static void StopUiaWorker()
    {
        Interlocked.Increment(ref _inputGeneration);
        var prior = Interlocked.Exchange(ref _worker, null);
        if (prior != null) _ = Task.Run(prior.Stop);
    }

    private sealed class UiaWorker
    {
        private readonly Process _process;
        private readonly int _pid;
        private readonly IntPtr _window;
        private readonly long _started;
        private int _stopped;

        internal UiaWorker(InputTarget target, long started)
        {
            _pid = target.Pid;
            _window = target.Window;
            _started = started;
            var folder = Path.GetDirectoryName(typeof(UiTools).Assembly.Location);
            var exe = Path.Combine(folder, "UiaWorker", "VsMcp.UiaWorker.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException();
            using var vs = Process.GetCurrentProcess();
            _process = Process.Start(new ProcessStartInfo(exe, $"{vs.Id} {_pid} {_window.ToInt64()} {_started}")
            {
                WorkingDirectory = Path.GetDirectoryName(exe),
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true
            });
        }

        internal bool Matches(InputTarget target, long started) =>
            target.Pid == _pid && target.Window == _window && started == _started && !_process.HasExited;

        internal void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
            try { if (!_process.HasExited) _process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally { _process.Dispose(); }
        }

        internal Task<string> ExchangeAsync(InputTarget target, UiaRequest request) =>
            request.ExchangeAsync(_process.StandardInput, _process.StandardOutput, target.Check);
    }

    private static async Task<string> SendActionAsync(InputTarget target, UiaRequest request)
    {
        target.Check();
        using var app = Process.GetProcessById(target.Pid);
        var started = app.StartTime.ToUniversalTime().Ticks;
        var worker = Volatile.Read(ref _worker);
        if (worker == null || !worker.Matches(target, started))
        {
            Interlocked.Exchange(ref _worker, null)?.Stop();
            target.Check();
            worker = new UiaWorker(target, started);
            Interlocked.Exchange(ref _worker, worker);
        }

        bool reuse = false;
        try
        {
            var remaining = (request.Deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (remaining <= 0) throw new TimeoutException();
            using var timer = new CancellationTokenSource();
            var timeout = Task.Delay((int)remaining, timer.Token);
            // Framework redirected streams can block before returning their Task.
            var exchange = Task.Run(() => worker.ExchangeAsync(target, request));
            if (await Task.WhenAny(exchange, timeout).ConfigureAwait(false) != exchange)
            {
                _ = exchange.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw new TimeoutException();
            }
            timer.Cancel();
            var reply = await exchange.ConfigureAwait(false);
            reuse = true;
            return reply;
        }
        finally
        {
            if (!reuse)
            {
                Interlocked.CompareExchange(ref _worker, null, worker);
                worker.Stop();
            }
        }
    }

    private static async Task<McpToolResult> RunPatternAsync(InputTarget target, string id, string name,
        string value, McpToolResult success, Func<Task<McpToolResult>> physicalFallback = null)
    {
        if (!await InputGate.WaitAsync(0).ConfigureAwait(false))
            return McpToolResult.Error("Another input operation is in progress.");
        string reply;
        try
        {
            bool byName = string.IsNullOrEmpty(id);
            var request = new UiaRequest(byName ? name : id, byName, value,
                Stopwatch.GetTimestamp() + UiaTimeoutSeconds * Stopwatch.Frequency - target.Clock.ElapsedTicks);
            reply = await Task.Run(() => SendActionAsync(target, request)).ConfigureAwait(false);
        }
        catch (InputStopped ex) { return McpToolResult.Error(ex.Message); }
        catch (FileNotFoundException) { return McpToolResult.Error("UIA worker missing. Reinstall the extension."); }
        catch (Exception)
        {
            return McpToolResult.Error("UIA operation unconfirmed. Inspect the target before issuing another action. Do not retry automatically.");
        }
        finally { InputGate.Release(); }

        switch (reply)
        {
            case "done": return success;
            case "ambiguous": return McpToolResult.Error("Expected exactly one matching control.");
            case "protected": return McpToolResult.Error("Disabled or protected control.");
            case "readonly": return McpToolResult.Error("A writable ValuePattern element is required.");
            case "unsupported" when physicalFallback != null:
                return await physicalFallback().ConfigureAwait(false);
            default: return McpToolResult.Error("The element must support InvokePattern.");
        }
    }
}
