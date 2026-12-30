using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;

namespace dnSpy.MCP.Core.Helpers {
    /// <summary>
    /// Finds the methods that must keep the same name. The runtime matches an override to its base
    /// method, and a public method to the interface method it implements, by name and signature.
    /// Explicit implementations are bound by a metadata row instead, so they are not included.
    /// </summary>
    internal sealed class MethodFamily {
        // Invalid metadata can make a type its own ancestor.
        private const int MaxAncestors = 1000;

        /// <summary>A type as seen from a derived type; Type is null when it could not be found.</summary>
        private sealed record Ancestor(ITypeDefOrRef Reference, TypeDef? Type, IList<TypeSig> Args);

        private readonly UTF8String _name;
        private readonly List<(MethodDef, MethodDef)> _links = new();
        /// <summary>Methods tied, or possibly tied, to a type that could not be found → why.</summary>
        private readonly Dictionary<MethodDef, string> _blocked = new();

        private MethodFamily(ModuleDef module, UTF8String name) {
            _name = name;
            var holders = module.GetTypes().Where(t => Slots(t).Any()).ToHashSet();
            foreach (var type in module.GetTypes()) {
                // Checked inside the module first: resolving other assemblies loads them.
                if (SelfAndBases(type, local: true).Concat(Interfaces(type, local: true))
                    .Any(a => a.Type is not null && holders.Contains(a.Type))) {
                    LinkOverrides(type);
                    if (!type.IsInterface)
                        LinkInterfaces(type);
                }
            }
        }

        /// <summary>Adds every related method. Returns why the methods cannot be renamed, or null.</summary>
        public static string? Expand(HashSet<MethodDef> methods, ModuleDef module) {
            foreach (var group in methods.Where(m => m.IsVirtual).GroupBy(m => m.Name).ToList()) {
                var family = new MethodFamily(module, group.Key);
                var members = group.ToHashSet();
                for (var before = 0; before != members.Count;) {
                    before = members.Count;
                    foreach (var (a, b) in family._links) {
                        if (members.Contains(a) || members.Contains(b)) {
                            members.Add(a);
                            members.Add(b);
                        }
                    }
                }

                if (members.FirstOrDefault(m => m.Module != module) is { } outside)
                    return OutsideReason(group.First(), outside.FullName);
                foreach (var member in members) {
                    if (family._blocked.TryGetValue(member, out var reason))
                        return reason;
                }
                methods.UnionWith(members);
            }
            return null;
        }

        private static string OutsideReason(MethodDef method, string other) =>
            $"'{method.DeclaringType.FullName}::{method.Name}' is tied by an override or an interface to {other} in another assembly, which would keep the old name.";

        private void Block(MethodDef method, ITypeDefOrRef missing) {
            var type = missing.ScopeType;
            if (HostType(type) is not { } host)
                _blocked[method] = $"{type.FullName} could not be found, so it is unknown whether '{method.DeclaringType.FullName}::{method.Name}' overrides or implements one of its members. Load the assembly that contains it first.";
            else if (host.GetInterfaces().Prepend(host)
                .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                .Any(m => m.IsVirtual && m.Name == _name.String))
                _blocked[method] = OutsideReason(method, type.FullName);
        }

        /// <summary>
        /// The same framework type in this process: the headless server cannot locate the framework
        /// of a .NET Core target, and the names of framework members do not change between versions.
        /// </summary>
        private static Type? HostType(ITypeDefOrRef type) {
            var assembly = type.DefinitionAssembly?.Name?.String;
            var isFramework = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
                .Split(Path.PathSeparator)
                .Any(p => string.Equals(Path.GetFileNameWithoutExtension(p), assembly, StringComparison.OrdinalIgnoreCase));
            return isFramework ? Assembly.Load(new AssemblyName(assembly!)).GetType(type.ReflectionFullName) : null;
        }

        private void LinkOverrides(TypeDef type) {
            foreach (var method in Slots(type).Where(m => !m.IsNewSlot)) {
                foreach (var ancestor in SelfAndBases(type).Skip(1)) {
                    if (ancestor.Type is null)
                        Block(method, ancestor.Reference);
                    else if (Find(ancestor, method.MethodSig) is { } overridden)
                        _links.Add((method, overridden));
                    else
                        continue;
                    break;
                }
            }
        }

        private void LinkInterfaces(TypeDef type) {
            foreach (var contract in Interfaces(type)) {
                if (contract.Type is null) {
                    foreach (var method in SelfAndBases(type, local: true).Where(a => a.Type is not null)
                        .SelectMany(a => Slots(a.Type!)).Where(m => m.IsPublic))
                        Block(method, contract.Reference);
                    continue;
                }
                foreach (var declared in Slots(contract.Type)) {
                    foreach (var ancestor in SelfAndBases(type)) {
                        if (ancestor.Type is null)
                            Block(declared, ancestor.Reference);
                        else if (ImplementsExplicitly(ancestor, contract, declared))
                            break;
                        else if (Find(ancestor, Seen(declared, contract.Args)) is { IsPublic: true } method)
                            _links.Add((method, declared));
                        else
                            continue;
                        break;
                    }
                }
            }
        }

        private bool ImplementsExplicitly(Ancestor type, Ancestor contract, MethodDef declared) =>
            type.Type!.Methods.SelectMany(m => m.Overrides).Any(o => {
                if (o.MethodDeclaration.Name != _name || o.MethodDeclaration.ResolveMethodDef() != declared)
                    return false;
                // IFoo<int> can be explicit while IFoo<string> on the same type is not.
                var args = Resolve(o.MethodDeclaration.DeclaringType, type.Args).Args;
                return args.Count == contract.Args.Count
                    && args.Zip(contract.Args).All(p => Comparer.Equals(p.First, p.Second));
            });

        /// <summary>Virtual methods with the name being changed.</summary>
        private IEnumerable<MethodDef> Slots(TypeDef type) =>
            type.Methods.Where(m => m.IsVirtual && !m.IsStatic && m.Name == _name);

        private MethodDef? Find(Ancestor type, MethodSig signature) =>
            Slots(type.Type!).FirstOrDefault(m => Comparer.Equals(Seen(m, type.Args), signature));

        // The same framework type can come from a facade in one module and its real home in another.
        private static SigComparer Comparer => new(SigComparerOptions.DontCompareTypeScope);

        private static MethodSig Seen(MethodDef method, IList<TypeSig> args) =>
            args.Count == 0 ? method.MethodSig
                : (MethodSig)GenericArgumentResolver.Resolve(method.MethodSig, args, Array.Empty<TypeSig>())!;

        private static IEnumerable<Ancestor> SelfAndBases(TypeDef type, bool local = false) {
            var current = new Ancestor(type, type, Array.Empty<TypeSig>());
            for (var i = 0; i < MaxAncestors; i++) {
                yield return current;
                if (current.Type?.BaseType is not { } parent)
                    yield break;
                current = Resolve(parent, current.Args, local);
            }
        }

        private static List<Ancestor> Interfaces(TypeDef type, bool local = false) {
            var found = type.Interfaces.Select(i => Resolve(i.Interface, Array.Empty<TypeSig>(), local)).ToList();
            for (var i = 0; i < found.Count && found.Count < MaxAncestors; i++) {
                if (found[i].Type is { } parent)
                    found.AddRange(parent.Interfaces.Select(x => Resolve(x.Interface, found[i].Args, local)));
            }
            return found;
        }

        private static Ancestor Resolve(ITypeDefOrRef reference, IList<TypeSig> outerArgs, bool local = false) {
            IList<TypeSig> args = Array.Empty<TypeSig>();
            if (reference is TypeSpec { TypeSig: GenericInstSig generic })
                args = outerArgs.Count == 0 ? generic.GenericArguments
                    : generic.GenericArguments.Select(a => GenericArgumentResolver.Resolve(a, outerArgs, Array.Empty<TypeSig>())).ToList();
            var definition = reference.ScopeType;
            return new Ancestor(reference, definition as TypeDef ?? (local ? null : definition.ResolveTypeDef()), args);
        }
    }
}
