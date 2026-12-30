using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace dnSpy.MCP.Core.Helpers {
    /// <summary>Copying and checking of CIL method bodies.</summary>
    internal static class IlBody {
        /// <summary>
        /// Copies a body for use in <paramref name="target"/>. Branches, handlers, locals and
        /// parameters are remapped; every other operand and type goes through the callbacks.
        /// </summary>
        public static CilBody Clone(CilBody source, MethodDef target,
            Func<object, object>? mapOperand = null, Func<TypeSig, TypeSig>? mapType = null) {

            var locals = source.Variables
                .Select(v => new Local(mapType is null ? v.Type : mapType(v.Type), v.Name))
                .ToList();
            var map = source.Instructions.ToDictionary(i => i, i => new Instruction(i.OpCode) { Offset = i.Offset });

            foreach (var (src, dst) in map) {
                dst.Operand = src.Operand switch {
                    null => null,
                    // A branch out of the body stays as it is, so Check can report it.
                    Instruction to => map.GetValueOrDefault(to, to),
                    IList<Instruction> many => many.Select(to => map.GetValueOrDefault(to, to)).ToArray(),
                    Local local => locals[local.Index],
                    Parameter p => target.Parameters[p.Index],
                    var other => mapOperand is null ? other : mapOperand(other),
                };
            }

            Instruction? Map(Instruction? i) => i is null ? null : map.GetValueOrDefault(i, i);
            var handlers = source.ExceptionHandlers.Select(eh => new ExceptionHandler(eh.HandlerType) {
                CatchType = eh.CatchType is null || mapOperand is null ? eh.CatchType : (ITypeDefOrRef)mapOperand(eh.CatchType),
                TryStart = Map(eh.TryStart),
                TryEnd = Map(eh.TryEnd),
                FilterStart = Map(eh.FilterStart),
                HandlerStart = Map(eh.HandlerStart),
                HandlerEnd = Map(eh.HandlerEnd),
            }).ToList();

            return new CilBody(source.InitLocals, source.Instructions.Select(i => map[i]).ToList(), handlers, locals) {
                MaxStack = source.MaxStack,
            };
        }

        /// <summary>
        /// Follows every reachable path and returns the first structural problem, or null.
        /// Checks stack depth and control flow, not operand types.
        /// </summary>
        public static string? Check(CilBody body, bool returnsValue, out ushort maxStack) {
            maxStack = 0;
            var code = body.Instructions;
            if (code.Count == 0)
                return "the body is empty";

            var indexOf = new Dictionary<Instruction, int>();
            for (var i = 0; i < code.Count; i++)
                indexOf[code[i]] = i;

            var depthAt = new int?[code.Count];
            var pending = new Stack<(int Index, int Depth)>();

            foreach (var eh in body.ExceptionHandlers) {
                foreach (var end in new[] { eh.TryStart, eh.TryEnd, eh.FilterStart, eh.HandlerStart, eh.HandlerEnd }) {
                    if (end is not null && !indexOf.ContainsKey(end))
                        return "an exception handler points outside the body";
                }
                if (eh.TryStart is null || eh.HandlerStart is null)
                    return "an exception handler has no try or handler start";
                // The runtime pushes the exception object for catch and filter blocks.
                pending.Push((indexOf[eh.HandlerStart], eh.IsCatch || eh.IsFilter ? 1 : 0));
                if (eh.FilterStart is not null)
                    pending.Push((indexOf[eh.FilterStart], 1));
            }
            pending.Push((0, 0));

            var max = 0;
            while (pending.Count > 0) {
                var (i, depth) = pending.Pop();
                while (true) {
                    if (i == code.Count)
                        return $"execution runs past the last instruction ({Label(code[i - 1])})";
                    var ins = code[i];
                    if (depthAt[i] is int known) {
                        if (known != depth)
                            return $"{Label(ins)}: stack holds {known} or {depth} values depending on the path taken";
                        break;
                    }
                    depthAt[i] = depth;
                    max = Math.Max(max, depth);

                    ins.CalculateStackUsage(returnsValue, out var pushes, out var pops);
                    if (pops == -1)
                        depth = 0;
                    else if (depth < pops)
                        return $"{Label(ins)}: {ins.OpCode.Name} needs {pops} value(s) on the stack but there are {depth}";
                    else
                        depth -= pops;
                    depth += pushes;
                    max = Math.Max(max, depth);

                    if (ins.OpCode.Code == Code.Ret && depth != 0)
                        return $"{Label(ins)}: {depth} extra value(s) left on the stack at ret";

                    var targets = ins.Operand switch {
                        Instruction one => new[] { one },
                        IList<Instruction> many => many,
                        _ => Array.Empty<Instruction>(),
                    };
                    foreach (var target in targets) {
                        if (!indexOf.TryGetValue(target, out var to))
                            return $"{Label(ins)}: branches to an instruction outside the body";
                        pending.Push((to, depth));
                    }

                    if (ins.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
                        break;
                    i++;
                }
            }

            maxStack = (ushort)Math.Min(max, ushort.MaxValue);
            return null;
        }

        public static string Label(Instruction i) => $"IL_{i.Offset:X4}";

        /// <summary>Operand text for IL listings. Member tokens are shown because patch_il accepts them.</summary>
        public static string FormatOperand(object? operand) => operand switch {
            null => "",
            MemberRef { IsFieldRef: true } f => $"{f.DeclaringType?.FullName}::{f.Name}{Token(f)}",
            IMethod m => $"{m.DeclaringType?.FullName}::{m.Name}{Token(m)}",
            IField f => $"{f.DeclaringType?.FullName}::{f.Name}{Token(f)}",
            ITypeDefOrRef t => t.FullName + Token(t),
            string s => $"\"{s}\"",
            Parameter p => string.IsNullOrEmpty(p.Name) ? $"A_{p.Index}" : p.Name,
            Local l => $"V_{l.Index} ({l.Type?.FullName})",
            IList<Instruction> targets => string.Join(", ", targets.Select(Label)),
            Instruction target => Label(target),
            _ => operand.ToString() ?? "",
        };

        // Rows created in memory have no metadata token until the module is saved.
        private static string Token(IMDTokenProvider p) => p.MDToken.Rid == 0 ? "" : $"  // 0x{p.MDToken.Raw:X8}";
    }
}
