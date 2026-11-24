using System.Buffers.Binary;
using System.Text;

namespace Starlark.Eval.Vm;

/// <summary>Human-readable disassembler for <see cref="CodeObject"/>, used by tests, debugging, and diagnostics.</summary>
internal static class Disassembler
{
    public static string Disassemble(CodeObject code, bool includeNested = true)
    {
        var sb = new StringBuilder();
        WriteCode(sb, code, includeNested);
        return sb.ToString();
    }

    private static void WriteCode(StringBuilder sb, CodeObject code, bool includeNested)
    {
        sb.AppendLine($"== {code.Name} (locals={code.LocalCount}, cells={code.CellCount}, free={code.Captures.Length}, globals={code.GlobalNames.Length}, maxStack={code.MaxStack}) ==");
        if (code.ReferencedGlobalSlots.Length > 0)
        {
            sb.Append("  refGlobals: ");
            sb.AppendLine(string.Join(", ", code.ReferencedGlobalSlots.Select(s => $"{s}:{code.GlobalNames[s]}")));
        }
        var bytes = code.Code;
        int pc = 0;
        while (pc < bytes.Length)
        {
            int start = pc;
            var op = (Opcode)bytes[pc++];
            int opCount = OpcodeInfo.OperandCount(op);
            int a = opCount >= 1 ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4)) : 0;
            int b = opCount >= 2 ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc + 4, 4)) : 0;
            int c = opCount >= 3 ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc + 8, 4)) : 0;
            pc += opCount * 4;

            sb.Append($"  {start,4}: {op,-18}");
            switch (op)
            {
                case Opcode.Const or Opcode.LoadUniversal or Opcode.SetAttr:
                    sb.Append($" #{a} ({FormatConst(code.Constants[a])})");
                    break;
                case Opcode.GetAttr or Opcode.LoadMethod:
                    sb.Append($" #{a} ({FormatConst(code.Constants[a])}), ic={b}");
                    break;
                case Opcode.CallMethod:
                    sb.Append($" argc={a}");
                    break;
                case Opcode.SmallInt:
                    sb.Append($" {a}");
                    break;
                case Opcode.LoadLocal or Opcode.StoreLocal:
                    sb.Append($" {a} ({code.LocalNames[a]})");
                    break;
                case Opcode.IncLocal:
                    sb.Append($" {a} ({code.LocalNames[a]}), {b:+#;-#;0}");
                    break;
                case Opcode.LoadCell or Opcode.StoreCell or Opcode.NewCell:
                    sb.Append($" {a} ({code.CellNames[a]})");
                    break;
                case Opcode.LoadFree:
                    sb.Append($" {a} ({code.FreeNames[a]})");
                    break;
                case Opcode.LoadGlobal or Opcode.StoreGlobal:
                    sb.Append($" {a} ({code.GlobalNames[a]})");
                    break;
                case Opcode.MakeFunction:
                    sb.Append($" fn#{a} ({code.NestedCodes[a].Name}), flags={b}");
                    break;
                case Opcode.Jump or Opcode.JumpIfFalse or Opcode.JumpIfTrue
                    or Opcode.JumpIfFalseOrPop or Opcode.JumpIfTrueOrPop or Opcode.IterNext:
                    sb.Append($" -> {a}");
                    break;
                case Opcode.InPlaceOp:
                    sb.Append($" {(Syntax.AssignOp)a}");
                    break;
                case Opcode.CallKw:
                    sb.Append($" pos={a}, kw=[{string.Join(", ", (string[])code.Constants[b].Ref!)}]");
                    break;
                case Opcode.FormatF:
                    sb.Append($" fmt=#{a}, count={b}");
                    break;
                default:
                    if (opCount == 1) sb.Append($" {a}");
                    else if (opCount == 2) sb.Append($" {a}, {b}");
                    else if (opCount == 3) sb.Append($" {a}, {b}, {c}");
                    break;
            }
            sb.AppendLine();
        }
        if (includeNested)
        {
            foreach (var nested in code.NestedCodes)
            {
                sb.AppendLine();
                WriteCode(sb, nested, includeNested: true);
            }
        }
    }

    private static string FormatConst(StarVal v) => v.Ref switch
    {
        string s => Repr.Quote(s),
        LoadSpec ls => $"load({ls.ModuleId})",
        CallStarSpec cs => $"star({cs.Kinds.Length})",
        _ => Repr.Of(v.ToObject()),
    };
}
