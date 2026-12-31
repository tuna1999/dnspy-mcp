using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.MD;
using dnlib.DotNet.Writer;
using dnlib.PE;
using dnSpy.MCP.Core.Mcp;

namespace dnSpy.MCP.Core.Tools {
    public sealed class AssemblyTools {
        private readonly McpContext _ctx;
        public AssemblyTools(McpContext ctx) => _ctx = ctx;

        [Description("Load a .NET DLL/EXE into dnSpy by absolute path. Returns the assembly name and type count on success. Use list_loaded_assemblies to verify.")]
        public string LoadAssembly(
            [Description("Absolute path to the DLL or EXE file")] string path) {

            if (string.IsNullOrWhiteSpace(path))
                return "Error: path is required.";

            if (!File.Exists(path))
                return $"Error: file not found: {path}";

            try {
                var result = _ctx.AssemblyLoader.Load(path);
                if (!result.Success)
                    return $"Error: {result.Error}";

                var loaded = result.Module!;
                if (loaded.Module is ModuleDef mod) {
                    var typeCount = mod.GetTypes().Count();
                    _ctx.Log.Info($"Loaded assembly: {mod.Assembly?.Name?.String ?? mod.Name} ({typeCount} types) from {path}");
                    return $"Loaded: {mod.Assembly?.Name?.String ?? mod.Name}\n  Path: {mod.Location}\n  Types: {typeCount}\n  MVID: {mod.Mvid}";
                }

                return $"Loaded (non-CLR or no module): {path}";
            }
            catch (Exception ex) {
                _ctx.Log.Error($"LoadAssembly failed: {path}: {ex.Message}");
                return $"Error loading '{path}': {ex.Message}";
            }
        }

        [Description("Unload (close) an assembly from dnSpy by its simple name (e.g. 'MyAssembly'). Case-insensitive. Use list_loaded_assemblies to see names. Returns how many documents were removed.")]
        public string CloseAssembly(
            [Description("Assembly simple name to remove (case-insensitive)")] string assemblyName) {

            if (string.IsNullOrWhiteSpace(assemblyName))
                return "Error: assemblyName is required.";

            // Snapshot matching names before removal so the close message can list them
            // even after the underlying documents are gone.
            var names = new List<string>();
            foreach (var loaded in _ctx.AssemblyLoader.GetDocuments()) {
                if (loaded.Module is ModuleDef mod) {
                    var name = mod.Assembly?.Name?.String ?? mod.Name;
                    if (string.Equals(name, assemblyName, StringComparison.OrdinalIgnoreCase))
                        names.Add(name);
                }
            }

            if (names.Count == 0)
                return $"No loaded assembly named '{assemblyName}'. Use list_loaded_assemblies to see what's loaded.";

            try {
                var removed = _ctx.AssemblyLoader.Close(assemblyName);
                _ctx.Log.Info($"Closed assembly '{assemblyName}' ({removed} document(s))");
                return $"Closed {removed} document(s) matching '{assemblyName}':\n  {string.Join("\n  ", names)}";
            }
            catch (Exception ex) {
                _ctx.Log.Error($"CloseAssembly failed: {assemblyName}: {ex.Message}");
                return $"Error closing '{assemblyName}': {ex.Message}";
            }
        }

        [Description("Unload every assembly, plus dependencies loaded while decompiling, to free memory. In-memory renames and patches that were not written with save_assembly are lost.")]
        public string CloseAllAssemblies() {
            var removed = _ctx.AssemblyLoader.CloseAll();
            _ctx.Log.Info($"Closed all assemblies ({removed} document(s))");
            return $"Closed {removed} document(s).";
        }

        [Description("Write a loaded assembly, including in-memory renames and patches, to a new file. Never overwrites an existing file.")]
        public string SaveAssembly(
            [Description("Assembly simple name to save (case-insensitive)")] string assemblyName,
            [Description("Absolute path of the new file")] string outputPath) {

            if (string.IsNullOrWhiteSpace(assemblyName) || string.IsNullOrWhiteSpace(outputPath))
                return "Error: assemblyName and outputPath are required.";
            if (!Path.IsPathFullyQualified(outputPath))
                return $"Error: outputPath must be absolute: {outputPath}";

            var modules = _ctx.AssemblyLoader.GetDocuments().Select(d => d.Module)
                .Where(m => string.Equals(m.Assembly?.Name?.String ?? m.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (modules.Count == 0)
                return $"No loaded assembly named '{assemblyName}'. Use list_loaded_assemblies to see what's loaded.";
            if (modules.Count > 1)
                return $"Error: {modules.Count} loaded assemblies are named '{assemblyName}'. Close the others first:\n  {string.Join("\n  ", modules.Select(m => m.Location))}";

            var module = modules[0];
            var note = "";
            FileStream file;
            try {
                file = new FileStream(outputPath, FileMode.CreateNew, FileAccess.ReadWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                return $"Error: cannot create '{outputPath}': {ex.Message}";
            }
            try {
                using (file) {
                    try {
                        Write(module, file, keepOldMaxStack: false);
                    }
                    catch (ModuleWriterException) {
                        // Obfuscated methods often defeat the max-stack calculation. Their original
                        // value is fine, and patched bodies carry their own.
                        file.SetLength(0);
                        Write(module, file, keepOldMaxStack: true);
                        note = "\n  Note: some methods have unusual IL; their original MaxStack was kept.";
                    }
                }
            }
            catch (Exception ex) {
                File.Delete(outputPath);
                _ctx.Log.Error($"SaveAssembly failed: {outputPath}: {ex.Message}");
                return $"Error saving '{assemblyName}': {ex.Message}";
            }

            if (ReadyToRunFlags(module) is not null)
                note += "\n  Note: the precompiled (ReadyToRun) code was removed, because .NET would run it instead of patched IL. The file may start slower.";
            if (module.IsStrongNameSigned)
                note += "\n  Note: the strong-name signature is no longer valid; re-sign the file if something checks it.";
            _ctx.Log.Info($"Saved assembly '{assemblyName}' to {outputPath}");
            return $"Saved: {outputPath}{note}";
        }

        private static void Write(ModuleDef module, Stream output, bool keepOldMaxStack) {
            var readyToRun = ReadyToRunFlags(module);
            // Mixed-mode files contain native code that only the native writer preserves.
            var native = readyToRun is null && module is ModuleDefMD { IsILOnly: false } md ? new NativeModuleWriterOptions(md, optimizeImageSize: false) : null;
            ModuleWriterOptionsBase options = native ?? (ModuleWriterOptionsBase)new ModuleWriterOptions(module);
            if (readyToRun is { } flags)
                MakeILOnly(options, module, flags);
            // Same as dnSpy's own save: keep interface order, see https://github.com/dotnet/roslyn/issues/3905
            options.MetadataOptions.Flags |= MetadataFlags.RoslynSortInterfaceImpl;
            // Obfuscated code looks up members and strings by token, which the writer cannot update.
            options.MetadataOptions.Flags |= MetadataFlags.PreserveAll;
            if (keepOldMaxStack)
                options.MetadataOptions.Flags |= MetadataFlags.KeepOldMaxStack;

            if (native is not null)
                ((ModuleDefMD)module).NativeWrite(output, native);
            else
                module.Write(output, (ModuleWriterOptions)options);
        }

        /// <summary>
        /// READYTORUN_FLAG_* of a file with precompiled code next to its IL, otherwise null.
        /// See https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/readytorun-format.md
        /// </summary>
        private static uint? ReadyToRunFlags(ModuleDef module) {
            if (module is not ModuleDefMD md)
                return null;
            var header = md.Metadata.ImageCor20Header.ManagedNativeHeader;
            if (header.VirtualAddress == 0 || header.Size < 12)
                return null;
            var reader = md.Metadata.PEImage.CreateReader(header.VirtualAddress);
            if (!reader.CanRead(12U) || reader.ReadUInt32() != 0x00525452) // "RTR"
                return null;
            reader.ReadUInt32(); // version
            return reader.ReadUInt32();
        }

        /// <summary>Undoes what the ReadyToRun compiler changed in the headers.</summary>
        private static void MakeILOnly(ModuleWriterOptionsBase options, ModuleDef module, uint readyToRunFlags) {
            options.Cor20HeaderOptions.Flags = (module.Cor20HeaderFlags & ~ComImageFlags.ILLibrary) | ComImageFlags.ILOnly;

            const uint platformNeutralSource = 1;
            var pe = options.PEHeadersOptions;
            if ((readyToRunFlags & platformNeutralSource) != 0) {
                pe.Machine = Machine.I386; // AnyCPU
                pe.ImageBase = null; // the 64-bit one does not fit
            }
            // Files for Linux and macOS have an OS-specific value that is only valid with precompiled code.
            else if (module.Machine.IsAMD64())
                pe.Machine = Machine.AMD64;
            else if (module.Machine.IsARM64())
                pe.Machine = Machine.ARM64;
            else if (module.Machine.IsARMNT())
                pe.Machine = Machine.ARMNT;
            else if (module.Machine.IsI386())
                pe.Machine = Machine.I386;
        }

        [Description("List all binaries currently loaded in dnSpy. Shows filename, assembly name, MVID, type count, and file path.")]
        public string ListLoadedAssemblies() {
            var docs = _ctx.AssemblyLoader.GetDocuments();
            if (docs.Count == 0)
                return "No assemblies loaded.";

            var sb = new StringBuilder();
            sb.AppendLine($"Loaded assemblies ({docs.Count}):\n");

            for (int i = 0; i < docs.Count; i++) {
                var loaded = docs[i];
                if (loaded.Module is not ModuleDef mod) continue;

                var typeCount = mod.GetTypes().Count();
                sb.AppendLine($"  [{i}] {mod.Name}");
                sb.AppendLine($"      Assembly:  {mod.Assembly?.Name?.String ?? "N/A"}");
                sb.AppendLine($"      MVID:      {mod.Mvid}");
                sb.AppendLine($"      Types:     {typeCount}");
                sb.AppendLine($"      Path:      {mod.Location ?? "(in-memory)"}");
                sb.AppendLine();
            }

            return sb.ToString();
        }

        [Description("Get overview of the currently loaded assembly. Returns module name, version, entry point, type count, and assembly references.")]
        public string AssemblyOverview(
            [Description("Optional assembly name to scope to (e.g. 'PVService')")] string? assemblyName = null) {
            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: No assemblies loaded.";

            if (string.IsNullOrEmpty(assemblyName)) {
                foreach (var loaded in _ctx.AssemblyLoader.GetDocuments()) {
                    if (loaded.Module is ModuleDef mod)
                        return FormatModuleOverview(mod);
                }
                return "No assembly loaded. Please open an assembly in dnSpy.";
            }

            foreach (var mod in _ctx.Resolver.GetModules(assemblyName)) {
                return FormatModuleOverview(mod);
            }

            return $"Assembly '{assemblyName}' not found. Use list_loaded_assemblies to see available assemblies.";
        }

        [Description("List namespaces, optionally scoped to one assembly by name (e.g. 'Hinet.Web'). Without assemblyName, aggregates across ALL loaded assemblies.")]
        public string AssemblyListNamespaces(
            [Description("Optional assembly name to scope to (e.g. 'Hinet.Web')")] string? assemblyName = null) {
            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: No assemblies loaded.";

            var modules = ScopeModules(assemblyName);
            if (modules.Count == 0)
                return $"Assembly '{assemblyName}' not found. Use list_loaded_assemblies to see available assemblies.";

            var namespaces = new SortedSet<string>();
            foreach (var mod in modules) {
                foreach (var type in mod.GetTypes()) {
                    if (!string.IsNullOrEmpty(type.Namespace))
                        namespaces.Add(type.Namespace);
                }
            }

            if (namespaces.Count == 0)
                return "No namespaces found.";

            var scope = string.IsNullOrEmpty(assemblyName) ? "all loaded assemblies" : $"'{assemblyName}'";
            return $"Namespaces in {scope} ({namespaces.Count}):\n" + string.Join("\n", namespaces);
        }

        [Description("List types, optionally filtered by regex pattern and scoped to one assembly by name. Without assemblyName, lists types across ALL loaded assemblies.")]
        public string AssemblyListTypes(
            [Description("Optional regex pattern to filter type full names")] string? pattern = null,
            [Description("Optional assembly name to scope to (e.g. 'Hinet.Web')")] string? assemblyName = null) {
            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: No assemblies loaded.";

            var modules = ScopeModules(assemblyName);
            if (modules.Count == 0)
                return $"Assembly '{assemblyName}' not found. Use list_loaded_assemblies to see available assemblies.";

            var types = new List<string>();
            foreach (var mod in modules) {
                foreach (var type in mod.GetTypes()) {
                    var fullName = type.FullName?.ToString();
                    if (string.IsNullOrEmpty(fullName)) continue;
                    if (pattern == null) {
                        types.Add(fullName);
                        continue;
                    }

                    try {
                        if (System.Text.RegularExpressions.Regex.IsMatch(fullName, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))) {
                            types.Add(fullName);
                        }
                    }
                    catch (System.Text.RegularExpressions.RegexMatchTimeoutException ex) {
                        // Regex too expensive on this type name; treat as no-match
                        // but trace it so pathological patterns are diagnosable.
                        _ctx.Log.Warn($"Regex timeout matching '{fullName}' against pattern '{pattern}': {ex.Message}");
                    }
                }
            }

            if (types.Count == 0)
                return pattern != null
                    ? $"No types match '{pattern}'."
                    : "No types found.";

            return $"Types ({types.Count}):\n" + string.Join("\n", types.OrderBy(t => t));
        }

        [Description("Get assembly references (DLLs, NuGet packages), optionally scoped to one assembly by name. Without assemblyName, lists references of ALL loaded assemblies.")]
        public string AssemblyGetReferences(
            [Description("Optional assembly name to scope to (e.g. 'Hinet.Web')")] string? assemblyName = null) {
            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: No assemblies loaded.";

            var modules = ScopeModules(assemblyName);
            if (modules.Count == 0)
                return $"Assembly '{assemblyName}' not found. Use list_loaded_assemblies to see available assemblies.";

            var sb = new StringBuilder();
            foreach (var mod in modules) {
                sb.AppendLine($"Module: {mod.Name}");
                sb.AppendLine($"Assembly: {mod.Assembly?.FullName ?? "N/A"}");
                sb.AppendLine();
                sb.AppendLine("References:");
                foreach (var asmRef in mod.GetAssemblyRefs())
                    sb.AppendLine($"  - {asmRef.FullName}");
            }
            return sb.Length == 0 ? "No assembly loaded." : sb.ToString();
        }

        /// <summary>
        /// Resolves modules for an optional assembly scope. Null/empty scope
        /// returns every loaded module; otherwise resolves via the MethodResolver
        /// (case-insensitive simple-name match). Empty result = unknown assembly.
        /// </summary>
        private List<ModuleDef> ScopeModules(string? assemblyName) {
            if (string.IsNullOrEmpty(assemblyName))
                return _ctx.AssemblyLoader.GetDocuments()
                    .Where(d => d.Module is ModuleDef)
                    .Select(d => d.Module)
                    .Cast<ModuleDef>()
                    .ToList();
            return _ctx.Resolver.GetModules(assemblyName).ToList();
        }

        private static string FormatModuleOverview(ModuleDef mod) {
            var sb = new StringBuilder();
            sb.AppendLine($"Module: {mod.Name}");
            sb.AppendLine($"Assembly: {mod.Assembly?.FullName ?? "N/A"}");
            sb.AppendLine($"Module Version ID: {mod.Mvid}");
            sb.AppendLine($"Runtime: {mod.RuntimeVersion}");

            if (mod.EntryPoint != null)
                sb.AppendLine($"Entry Point: {mod.EntryPoint.DeclaringType?.FullName}::{mod.EntryPoint.Name}");

            var types = mod.GetTypes().ToList();
            sb.AppendLine($"Type Count: {types.Count}");
            var nsCount = types.Select(t => t.Namespace).Where(ns => !string.IsNullOrEmpty(ns)).Distinct().Count();
            sb.AppendLine($"Namespace Count: {nsCount}");

            sb.AppendLine();
            sb.AppendLine("References:");
            foreach (var asmRef in mod.GetAssemblyRefs())
                sb.AppendLine($"  - {asmRef.FullName}");

            return sb.ToString();
        }
    }
}
