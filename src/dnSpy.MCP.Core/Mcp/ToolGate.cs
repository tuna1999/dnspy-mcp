using System;
using System.Threading;
using System.Threading.Tasks;

namespace dnSpy.MCP.Core.Mcp {
    /// <summary>How a tool call may overlap with other tool calls.</summary>
    public enum ToolAccess {
        /// <summary>Reads modules. Runs in parallel with everything except Exclusive.</summary>
        Shared,
        /// <summary>Drives the single debugger session: one at a time, but parallel with Shared.</summary>
        Serialized,
        /// <summary>Mutates or unloads modules. Runs alone.</summary>
        Exclusive,
    }

    /// <summary>
    /// Async reader/writer gate around every tool call, used by both transports. Closing a
    /// module unmaps its file, so a reader still walking it dies with an AccessViolationException
    /// that takes the whole process down; readers must therefore hold the gate too.
    /// A waiting exclusive call blocks new shared calls, so it cannot be starved.
    /// </summary>
    public sealed class ToolGate {
        private readonly SemaphoreSlim _turnstile = new(1, 1);
        private readonly SemaphoreSlim _serial = new(1, 1);
        private readonly object _sync = new();
        private int _readers;
        private TaskCompletionSource? _drained;

        /// <summary>Waits for access. Dispose the result exactly once, when the work has really ended.</summary>
        public async Task<IDisposable> EnterAsync(ToolAccess access, CancellationToken ct) {
            if (access == ToolAccess.Exclusive) {
                await EnterExclusiveAsync(ct).ConfigureAwait(false);
                return new Lease(() => _turnstile.Release());
            }

            if (access == ToolAccess.Shared) {
                await EnterSharedAsync(ct).ConfigureAwait(false);
                return new Lease(ExitShared);
            }

            // Queue on _serial first so waiting debugger calls don't hold off exclusive ones.
            await _serial.WaitAsync(ct).ConfigureAwait(false);
            try {
                await EnterSharedAsync(ct).ConfigureAwait(false);
            }
            catch {
                _serial.Release();
                throw;
            }
            return new Lease(() => { ExitShared(); _serial.Release(); });
        }

        public async ValueTask<T> RunAsync<T>(string toolName, Func<ValueTask<T>> work, CancellationToken ct) {
            using (await EnterAsync(ToolRegistry.GetAccess(toolName), ct).ConfigureAwait(false))
                return await work().ConfigureAwait(false);
        }

        private async Task EnterSharedAsync(CancellationToken ct) {
            await _turnstile.WaitAsync(ct).ConfigureAwait(false);
            lock (_sync) _readers++;
            _turnstile.Release();
        }

        private void ExitShared() {
            lock (_sync) {
                if (--_readers == 0)
                    _drained?.TrySetResult();
            }
        }

        private async Task EnterExclusiveAsync(CancellationToken ct) {
            await _turnstile.WaitAsync(ct).ConfigureAwait(false);
            // Holding the turnstile: no new reader can enter, so _readers only goes down.
            try {
                Task drained;
                lock (_sync) {
                    _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (_readers == 0)
                        _drained.SetResult();
                    drained = _drained.Task;
                }
                await drained.WaitAsync(ct).ConfigureAwait(false);
            }
            catch {
                _turnstile.Release();
                throw;
            }
        }

        private sealed class Lease : IDisposable {
            private readonly Action _release;
            public Lease(Action release) => _release = release;
            public void Dispose() => _release();
        }
    }
}
