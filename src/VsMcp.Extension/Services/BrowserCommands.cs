using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace VsMcp.Extension.Services
{
    internal sealed class BrowserCommands<TKey>
    {
        private sealed class Request
        {
            internal TaskCompletionSource<JObject> Reply;
            internal Func<JObject, JObject> SelectReply;
        }

        private int _closing;
        private readonly object _gate = new object();
        private readonly Dictionary<TKey, Task> _tails = new Dictionary<TKey, Task>();
        private readonly Dictionary<TKey, Request> _pending = new Dictionary<TKey, Request>();
        private readonly SemaphoreSlim _writer = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _closed = new CancellationTokenSource();
        private readonly Func<byte[], CancellationToken, Task> _write;
        private readonly Action _abort;
        private readonly TimeSpan _timeout;
        private readonly bool _abortOnTimeout;

        internal BrowserCommands(Func<byte[], CancellationToken, Task> write, Action abort,
            TimeSpan timeout, bool abortOnTimeout)
        {
            _write = write;
            _abort = abort;
            _timeout = timeout;
            _abortOnTimeout = abortOnTimeout;
        }

        internal bool IsClosed => _closed.IsCancellationRequested;
        internal int Count { get { lock (_gate) return _tails.Count; } }

        internal async Task<JObject> SendAsync(TKey key, byte[] bytes, Func<JObject, JObject> selectReply = null)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task previous;
            lock (_gate)
            {
                if (IsClosed) throw new IOException("Connection closed. Use web_connect to reconnect.");
                _tails.TryGetValue(key, out previous);
                _tails[key] = done.Task;
            }

            try
            {
                if (previous != null) await previous.ConfigureAwait(false);
                var reply = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                var request = new Request { Reply = reply, SelectReply = selectReply };
                await _writer.WaitAsync(_closed.Token).ConfigureAwait(false);
                try
                {
                    _closed.Token.ThrowIfCancellationRequested();
                    lock (_gate) _pending.Add(key, request);
                    await _write(bytes, _closed.Token).ConfigureAwait(false);
                }
                catch
                {
                    Close();
                    throw;
                }
                finally { _writer.Release(); }

                using (var timer = new CancellationTokenSource(_timeout))
                using (timer.Token.Register(() => reply.TrySetCanceled()))
                using (_closed.Token.Register(() => reply.TrySetCanceled()))
                {
                    try { return await reply.Task.ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        if (IsClosed) throw new IOException("Connection closed. Use web_connect to reconnect.");
                        // RDP has no request ID to distinguish a late reply from the next one.
                        if (_abortOnTimeout) Close();
                        throw new TimeoutException(_abortOnTimeout
                            ? "Firefox RDP command timed out. Use web_connect to reconnect."
                            : "CDP command timed out.");
                    }
                }
            }
            catch (OperationCanceledException) when (IsClosed)
            {
                throw new IOException("Connection closed. Use web_connect to reconnect.");
            }
            finally
            {
                lock (_gate)
                {
                    _pending.Remove(key);
                    if (_tails[key] == done.Task) _tails.Remove(key);
                }
                done.TrySetResult(true);
            }
        }

        internal bool Receive(TKey key, JObject message, Exception error = null)
        {
            Request request;
            lock (_gate)
                if (!_pending.TryGetValue(key, out request)) return false;
            if (error != null) return request.Reply.TrySetException(error);
            if (request.SelectReply != null)
            {
                message = request.SelectReply(message);
                if (message == null) return false;
            }
            return request.Reply.TrySetResult(message);
        }

        internal void Close()
        {
            if (Interlocked.Exchange(ref _closing, 1) != 0) return;
            _closed.Cancel();
            _abort();
        }
    }
}
