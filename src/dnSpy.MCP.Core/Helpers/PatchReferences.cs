using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using dnlib.PE;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace dnSpy.MCP.Core.Helpers {
    /// <summary>
    /// What a C# patch is compiled against: the assemblies the target itself references, plus a
    /// throwaway copy of the target in which every member is public and every name is valid C#.
    /// The patch ends up inside the target, so private access is legal at run time, and names
    /// mangled by an obfuscator would otherwise be impossible to write in C#.
    /// </summary>
    internal sealed class PatchReferences {
        private readonly ModuleDefMD _target;
        private readonly Dictionary<TypeDef, TypeDef> _copyOf = new();

        public List<MetadataReference> References { get; } = new();
        public string TargetName { get; }
        /// <summary>Full type name as the patch sees it → live type.</summary>
        public Dictionary<string, TypeDef> Types { get; } = new(StringComparer.Ordinal);
        /// <summary>Replacement member name (M_06000001, F_04000001) → live member.</summary>
        public Dictionary<string, IMemberDef> Members { get; } = new(StringComparer.Ordinal);
        /// <summary>Type full name → assembly that forwards it to its real home.</summary>
        public Dictionary<string, IAssembly> Facades { get; } = new(StringComparer.Ordinal);
        /// <summary>Simple names of assemblies taken from this process instead of the target's framework.</summary>
        public HashSet<string> FromHost { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Missing { get; } = new();

        public PatchReferences(ModuleDefMD target) {
            _target = target;
            TargetName = target.Assembly?.Name?.String ?? target.Name;
            References.Add(MetadataReference.CreateFromImage(BuildTargetCopy()));
            AddFrameworkReferences();
        }

        /// <summary>The counterpart of a live type in the compiled-against copy.</summary>
        public ITypeDefOrRef AsSeenByPatch(ITypeDefOrRef type) =>
            type is TypeDef td && _copyOf.TryGetValue(td, out var copy) ? copy : type;

        private byte[] BuildTargetCopy() {
            var image = _target.Metadata.PEImage;
            var layout = image is PEImage { IsFileImageLayout: false } ? ImageLayout.Memory : ImageLayout.File;
            var copy = ModuleDefMD.Load(new PEImage(image.CreateReader().ToArray(), layout, false));
            if (copy.Assembly is null)
                new AssemblyDefUser(TargetName).Modules.Add(copy);
            copy.IsILOnly = true;
            copy.VTableFixups = null;
            copy.Resources.Clear();

            // Two passes: a type's full name depends on its already renamed parents.
            foreach (var type in copy.GetTypes().ToList()) {
                if (type.IsGlobalModuleType)
                    continue;
                var live = _target.ResolveTypeDef(type.Rid);
                _copyOf[live] = type;
                Open(type, live);
            }
            foreach (var (live, type) in _copyOf)
                Types.TryAdd(type.FullName, live);

            var ms = new MemoryStream();
            copy.Write(ms, new ModuleWriterOptions(copy) {
                Logger = DummyLogger.NoThrowInstance,
                MetadataLogger = DummyLogger.NoThrowInstance,
            });
            return ms.ToArray();
        }

        private void Open(TypeDef type, TypeDef live) {
            type.Visibility = type.IsNested ? TypeAttributes.NestedPublic : TypeAttributes.Public;
            var ownArity = type.GenericParameters.Count - (type.DeclaringType?.GenericParameters.Count ?? 0);
            var suffix = ownArity > 0 ? $"`{ownArity}" : "";
            var name = live.Name.String;
            if (suffix.Length > 0 && name.EndsWith(suffix, StringComparison.Ordinal))
                name = name.Substring(0, name.Length - suffix.Length);
            var ns = live.Namespace.String;
            var valid = SyntaxFacts.IsValidIdentifier(name)
                && (ns.Length == 0 || ns.Split('.').All(SyntaxFacts.IsValidIdentifier));
            type.Namespace = valid ? ns : "";
            type.Name = (valid ? name : $"T_{live.MDToken.Raw:X8}") + suffix;
            DropConstraints(type.GenericParameters);

            foreach (var method in type.Methods) {
                var liveMethod = _target.ResolveMethod(method.Rid);
                method.Access = MethodAttributes.Public;
                method.MethodBody = null;
                method.RVA = 0;
                method.Name = method.IsConstructor || method.IsStaticConstructor
                    ? liveMethod.Name : (UTF8String)MemberName(liveMethod, 'M');
                DropConstraints(method.GenericParameters);
            }
            foreach (var field in type.Fields) {
                var liveField = _target.ResolveField(field.Rid);
                field.Access = FieldAttributes.Public;
                field.Name = MemberName(liveField, 'F');
            }
            // A field-like event and its now public backing field would be ambiguous.
            foreach (var ev in type.Events.Where(e => type.Fields.Any(f => f.Name == e.Name)).ToList())
                type.Events.Remove(ev);
        }

        private string MemberName(IMemberDef live, char kind) {
            if (SyntaxFacts.IsValidIdentifier(live.Name.String))
                return live.Name.String;
            var alias = $"{kind}_{live.MDToken.Raw:X8}";
            Members[alias] = live;
            return alias;
        }

        // The patch method redeclares the generic parameters without constraints.
        private static void DropConstraints(IEnumerable<GenericParam> parameters) {
            foreach (var p in parameters) {
                p.GenericParamConstraints.Clear();
                p.Flags &= GenericParamAttributes.VarianceMask;
            }
        }

        private void AddFrameworkReferences() {
            var hostPaths = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            // The core library comes first so that its forwards win.
            var corlib = _target.CorLibTypes.AssemblyRef;
            var queue = new Queue<IAssembly>(_target.GetAssemblyRefs().OrderByDescending(a => a.Name == corlib.Name));
            // The basics are split over several assemblies; the target may not reference them yet.
            var basics = corlib.Name == "System.Runtime"
                ? new[] {
                    "System.Console", "System.Collections", "System.Linq", "System.Memory", "System.Threading",
                    "System.Threading.Thread", "System.Runtime.InteropServices",
                }
                : corlib.Name == "mscorlib" && corlib.Version.Major == 4 ? new[] { "System", "System.Core" }
                : Array.Empty<string>();
            foreach (var name in basics)
                queue.Enqueue(new AssemblyNameInfo(corlib) { Name = name });

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TargetName };
            while (queue.Count > 0) {
                var asm = queue.Dequeue();
                if (!seen.Add(asm.Name))
                    continue;

                var path = _target.Context.AssemblyResolver.Resolve(asm, _target)?.ManifestModule?.Location;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) {
                    if (!hostPaths.TryGetValue(asm.Name, out path)) {
                        Missing.Add(asm.Name);
                        continue;
                    }
                    FromHost.Add(asm.Name);
                }
                References.Add(MetadataReference.CreateFromFile(path));

                using var module = ModuleDefMD.Load(path);
                var forwards = module.ExportedTypes.Where(t => t.MovedToAnotherAssembly).ToList();
                if (forwards.Count == 0)
                    continue;
                var facade = new AssemblyNameInfo(module.Assembly);
                foreach (var type in forwards)
                    Facades.TryAdd(type.FullName, facade);
                foreach (var next in module.GetAssemblyRefs())
                    queue.Enqueue(new AssemblyNameInfo(next));
            }
        }
    }
}
