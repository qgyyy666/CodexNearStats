using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

// The synthetic inputs are compiled beside the product for access to internal virtual
// sources. Check behavior-bearing IL, referenced member signatures, locals and exception
// handlers of the exercised policy against the independently loaded shipping assembly.
internal static class MethodParity
{
    private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Public |
        BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Dictionary<ushort, OpCode> Codes = typeof(OpCodes).GetFields()
        .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null))
        .ToDictionary(x => unchecked((ushort)x.Value));

    private static string TypeName(Type t)
    {
        if (t == null) return "";
        if (t.IsByRef) return TypeName(t.GetElementType()) + "&";
        if (t.IsPointer) return TypeName(t.GetElementType()) + "*";
        if (t.IsArray) return TypeName(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
        if (t.IsGenericParameter) return (t.DeclaringMethod == null ? "!" : "!!") + t.GenericParameterPosition;
        if (!t.IsGenericType)
        {
            // The Framework compiler includes this assembly's MVID in its generated storage type.
            string generated = "<PrivateImplementationDetails>{" + t.Module.ModuleVersionId.ToString("D").ToUpperInvariant() + "}";
            return t.FullName.Replace(generated, "<PrivateImplementationDetails>");
        }
        return t.GetGenericTypeDefinition().FullName + "<" + String.Join(",", t.GetGenericArguments().Select(TypeName)) + ">";
    }

    private static string Signature(MemberInfo m)
    {
        if (m is Type) return TypeName((Type)m);
        string name = TypeName(m.DeclaringType) + "." + m.Name;
        var method = m as MethodBase;
        if (method != null)
        {
            if (method.IsGenericMethod) name += "<" + String.Join(",", method.GetGenericArguments().Select(TypeName)) + ">";
            var info = method as MethodInfo;
            return name + "(" + String.Join(",", method.GetParameters().Select(p => TypeName(p.ParameterType))) +
                "):" + (info == null ? "" : TypeName(info.ReturnType));
        }
        var field = m as FieldInfo;
        if (field == null) return name;
        const string generatedPrefix = "$$method0x";
        if (TypeName(field.DeclaringType) == "<PrivateImplementationDetails>" && field.Name.StartsWith(generatedPrefix, StringComparison.Ordinal))
        {
            int end = field.Name.IndexOf('-', generatedPrefix.Length), token;
            if (end > generatedPrefix.Length && Int32.TryParse(field.Name.Substring(generatedPrefix.Length, end - generatedPrefix.Length),
                NumberStyles.HexNumber, CultureInfo.InvariantCulture, out token))
                // These digits are the compiler's pre-embedding method slot. Embedding COM
                // interop declarations renumbers it in both assemblies. Keep the within-method
                // field ordinal, storage type and any actual initialized bytes.
                name = "<compiler method storage>" + field.Name.Substring(end);
        }
        name += ":" + TypeName(field.FieldType);
        if ((field.Attributes & FieldAttributes.HasFieldRVA) != 0)
        {
            var data = new byte[Marshal.SizeOf(field.FieldType)];
            RuntimeHelpers.InitializeArray(data, field.FieldHandle);
            name += "=" + Convert.ToBase64String(data);
        }
        return name;
    }

    private static string Body(MethodBase method)
    {
        MethodBody body = method.GetMethodBody();
        if (body == null) return "(no IL)";
        var value = new StringBuilder();
        value.AppendLine(body.InitLocals + "/" + body.MaxStackSize);
        foreach (var local in body.LocalVariables) value.AppendLine(TypeName(local.LocalType) + "/" + local.IsPinned);
        foreach (var e in body.ExceptionHandlingClauses)
            value.AppendLine(String.Join("/", e.Flags, e.TryOffset, e.TryLength, e.HandlerOffset, e.HandlerLength,
                e.Flags == ExceptionHandlingClauseOptions.Clause ? TypeName(e.CatchType) : "",
                e.Flags == ExceptionHandlingClauseOptions.Filter ? e.FilterOffset : -1));
        var module = method.Module;
        var typeArgs = method.DeclaringType.GetGenericArguments();
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
        using (var bytes = new MemoryStream(body.GetILAsByteArray()))
        using (var r = new BinaryReader(bytes))
        {
            while (bytes.Position < bytes.Length)
            {
                ushort code = r.ReadByte();
                if (code == 0xfe) code = (ushort)(0xfe00 | r.ReadByte());
                OpCode op = Codes[code]; value.Append(op.Name).Append(' ');
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.InlineField: case OperandType.InlineMethod: case OperandType.InlineTok: case OperandType.InlineType:
                        value.Append(Signature(module.ResolveMember(r.ReadInt32(), typeArgs, methodArgs))); break;
                    case OperandType.InlineString:
                        string literal = module.ResolveString(r.ReadInt32()); value.Append(literal.Length).Append(':').Append(literal); break;
                    case OperandType.InlineSig:
                        value.Append(Convert.ToBase64String(module.ResolveSignature(r.ReadInt32()))); break;
                    case OperandType.InlineSwitch:
                        int count = r.ReadInt32(); value.Append(Convert.ToBase64String(r.ReadBytes(4 * count))); break;
                    case OperandType.ShortInlineI: case OperandType.ShortInlineVar: case OperandType.ShortInlineBrTarget:
                        value.Append(r.ReadByte()); break;
                    case OperandType.InlineVar: value.Append(r.ReadUInt16()); break;
                    case OperandType.InlineI: case OperandType.InlineBrTarget: case OperandType.ShortInlineR:
                        value.Append(r.ReadUInt32()); break;
                    case OperandType.InlineI8: case OperandType.InlineR: value.Append(r.ReadUInt64()); break;
                    default: throw new NotSupportedException(op.OperandType.ToString());
                }
                value.AppendLine();
            }
        }
        return value.ToString();
    }

    internal static int Verify(Assembly release)
    {
        var wanted = new HashSet<string>(new[] {
            "Observer", "ObservationInputs", "Projection", "MatchRule", "SelectionFence", "ProbeBackoff", "HostIdentity",
            "SurfaceProbe", "SurfaceWitness", "LedgerRecords", "CompatibilityReadout"
        }.Select(name => "DesktopMonitor.Nearby." + name), StringComparer.Ordinal);
        wanted.Add("DesktopMonitor.Reducer"); wanted.Add("DesktopMonitor.MonitorService");
        var fixture = Assembly.GetExecutingAssembly();
        int methods = 0;
        foreach (Type type in release.GetTypes())
        {
            Type outer = type; while (outer.IsNested) outer = outer.DeclaringType;
            if (!wanted.Contains(outer.FullName)) continue;
            Type other = fixture.GetType(type.FullName, true);
            var compare = other.GetMethods(Declared).Cast<MethodBase>().Concat(other.GetConstructors(Declared)).ToDictionary(Signature);
            foreach (MethodBase method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
            {
                string expected = Body(method), actual = Body(compare[Signature(method)]);
                if (!String.Equals(expected, actual, StringComparison.Ordinal))
                {
                    string[] left = expected.Split('\n'), right = actual.Split('\n');
                    int at = 0; while (at < Math.Min(left.Length, right.Length) && left[at] == right[at]) at++;
                    string detail = at < left.Length && at < right.Length ? left[at].TrimEnd() + " / " + right[at].TrimEnd() : "body length";
                    throw new InvalidOperationException("Release/test IL mismatch at " + type.Name + "." + method.Name + " (" + detail + ")");
                }
                methods++;
            }
        }
        foreach (string name in wanted) release.GetType(name, true);
        return methods;
    }
}
