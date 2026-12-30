using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace dnSpy.MCP.Core.Helpers {
    /// <summary>Thrown when patch compilation fails with a user-facing error.</summary>
    public sealed class PatchCompileException : Exception {
        public PatchCompileException(string message) : base(message) { }
    }

    /// <summary>
    /// Compiles C# statements into a body for an existing method. The statements become a static
    /// method whose parameters line up with the target's IL arguments, declared in a class with
    /// the target type's generic parameters so generic variable numbers line up as well.
    /// </summary>
    internal sealed class PatchCompiler {
        private const string PatchClass = "__Patch";

        private static readonly Dictionary<string, string> s_keywords = new(StringComparer.Ordinal) {
            { "System.Int32", "int" }, { "System.Int64", "long" },
            { "System.Int16", "short" }, { "System.Byte", "byte" },
            { "System.SByte", "sbyte" }, { "System.Boolean", "bool" },
            { "System.Char", "char" }, { "System.String", "string" },
            { "System.Object", "object" }, { "System.Void", "void" },
            { "System.Single", "float" }, { "System.Double", "double" },
            { "System.UInt32", "uint" }, { "System.UInt64", "ulong" },
            { "System.UInt16", "ushort" },
        };

        private readonly MethodDef _method;
        private readonly PatchReferences _refs;
        private readonly List<string> _typeParams;
        private readonly List<string> _methodParams;

        private PatchCompiler(MethodDef method, ModuleDefMD module) {
            _method = method;
            _refs = new PatchReferences(module);
            var used = new HashSet<string>(StringComparer.Ordinal);
            _typeParams = method.DeclaringType.GenericParameters.Select((p, i) => UniqueName(p.Name, $"T{i}", used)).ToList();
            _methodParams = method.GenericParameters.Select((p, i) => UniqueName(p.Name, $"M{i}", used)).ToList();
        }

        public static CilBody Compile(MethodDef method, string statements, CancellationToken ct) {
            if (method.Module is not ModuleDefMD module)
                throw new PatchCompileException("Only modules loaded from a file or memory image can be patched with C#. Use patch_il.");

            var compiler = new PatchCompiler(method, module);
            var patched = compiler.CompileSource(compiler.BuildSource(statements), ct);
            var mapper = new Mapper(module, compiler._refs);
            var importer = new Importer(module, ImporterOptions.TryToUseDefs, GenericParamContext.Create(method), mapper);
            mapper.Importer = importer;
            return IlBody.Clone(patched.Body, method, o => Import(importer, o), importer.Import);
        }

        private string BuildSource(string statements) {
            var parameters = new List<string>();
            var used = new HashSet<string>(StringComparer.Ordinal);
            var type = _method.DeclaringType;

            if (!_method.IsStatic) {
                var self = TypeName(type, type.GenericParameters.Select(p => (TypeSig)new GenericVar(p.Number)).ToList());
                used.Add("@this");
                parameters.Add($"{(type.IsValueType ? "ref " : "")}{self} @this");
            }
            foreach (var p in _method.Parameters.Where(p => p.IsNormalMethodParameter))
                parameters.Add($"{TypeName(p.Type)} {UniqueName(p.Name, $"arg{p.MethodSigIndex}", used)}");

            static string Generics(List<string> names) => names.Count == 0 ? "" : $"<{string.Join(", ", names)}>";
            return $@"using System;
public static unsafe class {PatchClass}{Generics(_typeParams)} {{
    public static {TypeName(_method.ReturnType)} PatchedMethod{Generics(_methodParams)}({string.Join(", ", parameters)}) {{
#line 1 ""patch""
{statements}
    }}
}}";
        }

        private MethodDef CompileSource(string source, CancellationToken ct) {
            var compilation = CSharpCompilation.Create("__PatchAsm",
                new[] { CSharpSyntaxTree.ParseText(source, cancellationToken: ct) },
                _refs.References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release, allowUnsafe: true));

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var ms = new MemoryStream();
            try {
                var result = compilation.Emit(ms, cancellationToken: limit.Token);
                if (!result.Success) {
                    var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Select(d => $"{d.Id} (line {d.Location.GetMappedLineSpan().StartLinePosition.Line + 1}): {d.GetMessage()}");
                    var missing = _refs.Missing.Count == 0 ? "" : $"\nReferences that could not be found: {string.Join(", ", _refs.Missing)}";
                    throw new PatchCompileException($"Compilation errors:\n{string.Join("\n", errors)}{missing}");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                throw new PatchCompileException("Compilation timed out (10s). Simplify the patch body.");
            }

            return ModuleDefMD.Load(ms.ToArray()).Types
                .First(t => t.Name.StartsWith(PatchClass))
                .Methods.First(m => m.Name == "PatchedMethod");
        }

        private static object Import(Importer importer, object operand) => operand switch {
            MemberRef { IsFieldRef: true } f => ToDefinition(importer.Import((IField)f)),
            FieldDef f => importer.Import((IField)f),
            IMethod m => ToDefinition(importer.Import(m)),
            ITypeDefOrRef t => importer.Import(t),
            MethodSig s => importer.Import(s),
            _ => operand,
        };

        /// <summary>
        /// The target's own members must be used directly: a reference finds them by name, so
        /// renaming the member later would leave the patch calling something that is gone.
        /// </summary>
        private static object ToDefinition(object imported) {
            switch (imported) {
            case MethodSpec spec:
                spec.Method = (IMethodDefOrRef)ToDefinition(spec.Method);
                return spec;
            case MemberRef { Class: TypeDef owner } r:
                return (r.IsFieldRef
                    ? owner.FindField(r.Name, r.FieldSig, SigComparerOptions.DontCompareTypeScope)
                    : (object?)owner.FindMethod(r.Name, r.MethodSig, SigComparerOptions.DontCompareTypeScope)) ?? r;
            default:
                return imported;
            }
        }

        private string TypeName(TypeSig? sig) {
            sig = sig.RemovePinnedAndModifiers();
            switch (sig) {
            case ByRefSig: return "ref " + TypeName(sig.Next);
            case PtrSig: return TypeName(sig.Next) + "*";
            // C# reads int[][,] left to right, metadata nests the other way round.
            case SZArraySig:
            case ArraySig:
                var ranks = "";
                while (sig is SZArraySig or ArraySig) {
                    ranks += sig is ArraySig a ? $"[{new string(',', (int)a.Rank - 1)}]" : "[]";
                    sig = sig.Next.RemovePinnedAndModifiers();
                }
                return TypeName(sig) + ranks;
            case GenericVar v when v.Number < _typeParams.Count: return _typeParams[(int)v.Number];
            case GenericMVar v when v.Number < _methodParams.Count: return _methodParams[(int)v.Number];
            case GenericInstSig g: return TypeName(g.GenericType.TypeDefOrRef, g.GenericArguments);
            // Same size and stack type; the patch can still cast it to a delegate*.
            case FnPtrSig: return "global::System.IntPtr";
            case TypeDefOrRefSig t:
                return s_keywords.TryGetValue(t.FullName, out var keyword) && t is CorLibTypeSig
                    ? keyword : TypeName(t.TypeDefOrRef, Array.Empty<TypeSig>());
            default:
                throw new PatchCompileException($"The signature of {_method.FullName} uses {sig?.FullName ?? "an unknown type"}, which cannot be written in C#. Use patch_il.");
            }
        }

        private string TypeName(ITypeDefOrRef type, IList<TypeSig> args) {
            type = _refs.AsSeenByPatch(type);
            var chain = new List<ITypeDefOrRef>();
            for (ITypeDefOrRef? t = type; t is not null; t = t.DeclaringType)
                chain.Insert(0, t);

            var sb = new StringBuilder("global::");
            if (!string.IsNullOrEmpty(chain[0].Namespace))
                sb.Append(string.Join(".", chain[0].Namespace.Split('.').Select(Identifier))).Append('.');
            var next = 0;
            for (var i = 0; i < chain.Count; i++) {
                var name = chain[i].Name.String;
                var tick = name.LastIndexOf('`');
                var arity = 0;
                if (tick >= 0 && int.TryParse(name.Substring(tick + 1), out arity))
                    name = name.Substring(0, tick);
                sb.Append(i == 0 ? "" : ".").Append(Identifier(name));
                if (arity > 0) {
                    if (next + arity > args.Count)
                        throw new PatchCompileException($"Generic arguments of {type.FullName} do not match its definition. Use patch_il.");
                    sb.Append('<').Append(string.Join(", ", args.Skip(next).Take(arity).Select(TypeName))).Append('>');
                    next += arity;
                }
            }
            return sb.ToString();
        }

        private string Identifier(string name) {
            if (!SyntaxFacts.IsValidIdentifier(name))
                throw new PatchCompileException($"The signature of {_method.FullName} uses the name '{name}', which is not valid in C#. Use patch_il.");
            return SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;
        }

        private static string UniqueName(string? name, string fallback, HashSet<string> used) {
            if (name is null || !SyntaxFacts.IsValidIdentifier(name))
                name = fallback;
            else if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None)
                name = "@" + name;
            while (!used.Add(name))
                name = "_" + name;
            return name;
        }

        /// <summary>Turns references made by the compiled patch into references the target module can hold.</summary>
        private sealed class Mapper : ImportMapper {
            private readonly ModuleDefMD _target;
            private readonly PatchReferences _refs;
            private readonly Dictionary<string, AssemblyRef> _added = new(StringComparer.OrdinalIgnoreCase);
            public Importer Importer;

            public Mapper(ModuleDefMD target, PatchReferences refs) {
                _target = target;
                _refs = refs;
            }

            public override ITypeDefOrRef? Map(ITypeDefOrRef source) => source switch {
                TypeDef => throw HelperTypeUsed(),
                TypeRef r => MapRef(r),
                _ => null,
            };
            public override IField Map(FieldDef source) => throw HelperTypeUsed();
            public override IMethod Map(MethodDef source) => throw HelperTypeUsed();

            public override MemberRef? Map(MemberRef source) {
                if (!_refs.Members.TryGetValue(source.Name, out var live))
                    return null;
                // Only our own replacement names look like this, so the owner is a target type.
                return _target.UpdateRowId(new MemberRefUser(_target, live.Name) {
                    Signature = Importer.Import(source.Signature),
                    Class = Importer.Import(source.DeclaringType),
                });
            }

            private static PatchCompileException HelperTypeUsed() => new(
                "This patch compiles to extra helper types, which cannot be copied into the target. " +
                "Avoid lambdas, local functions, iterators, async, anonymous types, array initializers and large string switches, or use patch_il.");

            private ITypeDefOrRef MapRef(TypeRef type) {
                var asm = type.DefinitionAssembly;
                if (asm.Name == _refs.TargetName && _refs.Types.TryGetValue(type.FullName, out var live))
                    return live;
                IResolutionScope scope = type.DeclaringType is TypeRef outer
                    ? (IResolutionScope)MapRef(outer) : MapAssembly(type.FullName, asm);
                return _target.UpdateRowId(new TypeRefUser(_target, type.Namespace, type.Name, scope));
            }

            /// <summary>
            /// The compiler names the assembly that really defines a type (System.Private.CoreLib).
            /// Prefer what the target already references, then the public facade for that type.
            /// </summary>
            private AssemblyRef MapAssembly(string typeName, IAssembly asm) {
                if (Existing(asm.Name) is { } direct)
                    return direct;
                if (_refs.Facades.TryGetValue(typeName, out var facade)) {
                    if (Existing(facade.Name) is { } viaFacade)
                        return viaFacade;
                    asm = facade;
                }
                // Implementation assemblies differ between runtime versions, so a file referencing one breaks elsewhere.
                if (asm.Name.StartsWith("System.Private."))
                    throw new PatchCompileException($"{typeName} can only be reached through {asm.Name}, which would tie the target to one runtime version. Use another type, or patch_il.");

                var added = new AssemblyRefUser(asm);
                if (_refs.FromHost.Contains(asm.Name)) {
                    // Compiled against this process's framework, which can be newer than the one the
                    // target runs on. .NET 5+ versions its facades together; before that 4.0 is a safe floor.
                    var corlib = _target.CorLibTypes.AssemblyRef.Version;
                    added.Version = corlib.Major >= 5 ? corlib : new Version(4, 0, 0, 0);
                }
                return _added[asm.Name] = _target.UpdateRowId(added);
            }

            private AssemblyRef? Existing(UTF8String name) =>
                _added.GetValueOrDefault(name) ?? _target.GetAssemblyRefs().FirstOrDefault(a => a.Name == name);
        }
    }
}
