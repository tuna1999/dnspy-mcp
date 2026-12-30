using System.Threading;

namespace dnSpy.MCP.Core.Mcp {
    /// <summary>
    /// Ambient per-call cancellation. McpServerHost opens a scope around tool.Invoke so the
    /// timeout actually CANCELS in-flight work (decompilers honor this via DecompilationContext).
    /// Tools/decompiler adapters read <see cref="Token"/>; when no host scope is open (unit
    /// tests, Headless stdio) it is CancellationToken.None — same behavior as before.
    /// AsyncLocal: Task.Run in the host captures the value set before Invoke.
    /// </summary>
    public static class ToolCallScope {
        private static readonly AsyncLocal<CancellationToken?> _current = new();

        public static CancellationToken Token => _current.Value ?? CancellationToken.None;

        /// <summary>Set the ambient token for this logical call flow. Reset to None after.</summary>
        public static void Set(CancellationToken ct) => _current.Value = ct;
    }
}
