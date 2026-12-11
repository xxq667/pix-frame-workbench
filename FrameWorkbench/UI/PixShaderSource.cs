using System.IO;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal static class PixShaderSource
{
    internal sealed record OutlineItem(string Name, int Line, string[] Calls);
    internal readonly record struct ValueSelection(int Offset, int Length);

    private static readonly Regex NonCode = new("//[^\\r\\n]*|/\\*[\\s\\S]*?\\*/|\"(?:\\\\.|[^\"\\\\])*\"", RegexOptions.CultureInvariant);
    private static readonly Regex Name = new(@"\A[A-Za-z_]\w*\z", RegexOptions.CultureInvariant);
    private static readonly Regex PreviewValue = new(@"\A(?<name>[A-Za-z_]\w*)(?:\.(?<component>[xyzwrgba]))?\z", RegexOptions.CultureInvariant);
    private static readonly Regex HlslFunction = new(@"(?m)^\s*(?:(?:inline|static|precise)\s+)*\w+(?:\s*<[^>\r\n]+>)?\s+(?<name>[A-Za-z_]\w*)\s*\([^{};]*\)\s*(?::\s*\w+\s*)?\{", RegexOptions.CultureInvariant);
    private static readonly Regex IlFunction = new(@"(?m)^\s*define\s+[^\r\n@]+@(?<name>[\w.$-]+)\([^\r\n]*\)[^\r\n]*\{", RegexOptions.CultureInvariant);

    internal static string? EntryFromIl(string il)
    {
        var entry = Regex.Match(il, @"(?m)^!dx\.entryPoints\s*=\s*!\{!(?<id>\d+)\s*\}");
        if (entry.Success)
        {
            var record = Regex.Match(il, $@"(?m)^!{entry.Groups["id"].Value}\s*=\s*!\{{[^\r\n]*?@(?<name>[A-Za-z_]\w*)\s*,");
            if (record.Success) return record.Groups["name"].Value;
        }
        var definitions = IlFunction.Matches(il);
        return definitions.Count == 1 && Name.IsMatch(definitions[0].Groups["name"].Value) ? definitions[0].Groups["name"].Value : null;
    }

    internal static string RewriteRecoveredEntry(string source, string entry)
    {
        if (!Name.IsMatch(entry)) throw new ArgumentException("捕获入口不是可编译的 HLSL 标识符。");
        var functions = HlslFunction.Matches(Mask(source)).Cast<Match>().Select(match => match.Groups["name"]).ToArray();
        if (functions.Count(name => name.Value == entry) == 1) return source;
        if (functions.Where(name => name.Value == "main").ToArray() is not [var main])
            throw new InvalidDataException("RenoDX 恢复稿没有可确认的入口函数。");
        return source[..main.Index] + entry + source[(main.Index + main.Length)..];
    }

    internal static OutlineItem[] Outline(string source, bool il)
    {
        string code = il ? source : Mask(source);
        var bodies = (il ? IlFunction : HlslFunction).Matches(code).Cast<Match>().Take(256).ToArray();
        var unique = bodies.GroupBy(match => match.Groups["name"].Value, StringComparer.Ordinal)
            .Where(matches => matches.Count() == 1).Select(matches => matches.Key).ToHashSet(StringComparer.Ordinal);
        return bodies.Select(function =>
        {
            var name = function.Groups["name"];
            int start = function.Index + function.Length;
            int end = EndOfBlock(code, start);
            string[] calls = end < 0 ? [] : Regex.Matches(code[start..end], il ? @"\bcall\b[^\r\n@]*@([\w.$-]+)\(" : @"(?<![\w.])([A-Za-z_]\w*)\s*\(")
                .Select(call => call.Groups[1].Value).Where(unique.Contains).Distinct().ToArray();
            return new OutlineItem(name.Value, code.AsSpan(0, name.Index).Count('\n') + 1, calls);
        }).ToArray();
    }

    internal static ValueSelection SelectPreviewValue(string source, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > source.Length - length)
            throw new ArgumentException("请选择 HLSL 中的变量名或单个分量，例如 color.r。");
        string code = Mask(source);
        if (length == 0)
        {
            // WPF gives an insertion position, including the position just after a word.
            int end = offset;
            while (end < code.Length && (TokenCharacter(code[end]) || code[end] == '.')) end++;
            while (offset > 0 && (TokenCharacter(code[offset - 1]) || code[offset - 1] == '.')) offset--;
            length = end - offset;
        }
        if (length == 0 || !PreviewValue.IsMatch(source.Substring(offset, length)) ||
            !IsCodeValue(source, code, offset, length))
            throw new ArgumentException("请将光标放在变量名中，或选中一个变量名或单分量，例如 color.r。");
        return new(offset, length);
    }

    internal static string Preview(string source, string entry, int offset, int length, int slot)
    {
        if (!Name.IsMatch(entry) || offset < 0 || length < 1 || offset > source.Length - length)
            throw new ArgumentException("请选择着色器源码中的数值变量或分量。");
        string value = source.Substring(offset, length);
        var valueMatch = PreviewValue.Match(value);
        if (!valueMatch.Success)
            throw new ArgumentException("请选择一个变量名，或单个 swizzle 分量，例如 color.r。");
        string masked = Mask(source);
        if (!IsCodeValue(source, masked, offset, length))
            throw new ArgumentException("所选文本不是源码里的完整值。");
        if (Regex.IsMatch(masked, @"(?m)^\s*#\s*(?:if|ifdef|ifndef|else|elif|endif)\b") ||
            masked.Contains("PixWorkbenchPreviewValue", StringComparison.Ordinal))
            throw new InvalidOperationException("RT 预览需要没有条件预处理的独立 HLSL 源码。");
        string semantic = slot == 0 ? "SV_Target(?:0)?" : $"SV_Target{slot}";
        var signature = Regex.Matches(masked,
            $@"\b(?<output>float[34])\s+{Regex.Escape(entry)}\s*\((?<args>[^{{}};]*)\)\s*:\s*{semantic}\s*\{{",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Cast<Match>().ToArray();
        if (signature is not [var function])
            throw new InvalidOperationException("当前 RT 预览需要入口直接返回 float3 或 float4 到所选 SV_Target。");
        int start = function.Index + function.Length;
        int end = EndOfBlock(masked, start);
        if (end < start || offset < start || offset >= end)
            throw new InvalidOperationException("请选择 PS 入口函数内的值。");
        string variable = valueMatch.Groups["name"].Value;
        string escaped = Regex.Escape(variable);
        string body = masked[start..end];
        int depth = 0;
        var returns = new List<Match>();
        Match? declaration = null;
        string localPattern = $@"\b(?<type>(?:float|half|int|uint)[1-4]?)\s+{escaped}\s*=";
        foreach (Match token in Regex.Matches(body, $@"(?<brace>[{{}}])|(?<decl>{localPattern})|(?<return>\breturn\s+(?<expression>[^;{{}}]+);)") )
        {
            if (token.Groups["brace"].Success) depth += token.Value == "{" ? 1 : -1;
            if (token.Groups["decl"].Success)
            {
                if (depth != 0 || declaration != null) throw new InvalidOperationException("该变量只在部分路径中可用或有同名声明。");
                declaration = token;
            }
            if (token.Groups["return"].Success) returns.Add(token);
        }
        var parameter = Regex.Match(function.Groups["args"].Value, $@"\b(?<type>(?:float|half|int|uint)[1-4]?)\s+{escaped}\s*(?=[:,]|\z)");
        string type = declaration?.Groups["type"].Value ?? parameter.Groups["type"].Value;
        if (type.Length == 0 || returns.Count == 0 || (declaration != null && returns.Any(ret => ret.Index <= declaration.Index)))
            throw new InvalidOperationException("无法确认变量的数值类型，或变量在某条返回路径上不可用。");
        int components = char.IsAsciiDigit(type[^1]) ? type[^1] - '0' : 1;
        string rgb = valueMatch.Groups["component"].Success || components == 1 ? $"({value}).xxx" : components switch
        {
            2 => $"float3({value}, 0)",
            _ => $"({value}).xyz",
        };
        var result = new System.Text.StringBuilder(source);
        foreach (var ret in returns.AsEnumerable().Reverse())
        {
            var expression = ret.Groups["expression"];
            int index = start + expression.Index;
            result.Remove(index, expression.Length);
            result.Insert(index, $"PixWorkbenchPreviewValue(({source.Substring(index, expression.Length)}), {rgb})");
        }
        // Keep the original result available for invalid probe values and preserve alpha for blending.
        string helper = function.Groups["output"].Value.Equals("float3", StringComparison.OrdinalIgnoreCase)
            ? "float3 PixWorkbenchPreviewValue(float3 color, float3 value) { return all(isfinite(value)) ? saturate(value) : color; }\n"
            : "float4 PixWorkbenchPreviewValue(float4 color, float3 value) { return all(isfinite(value)) ? float4(saturate(value), color.a) : color; }\n";
        return result.Insert(0, helper).ToString();
    }

    private static bool TokenCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static bool IsCodeValue(string source, string code, int offset, int length) =>
        code.AsSpan(offset, length).SequenceEqual(source.AsSpan(offset, length)) &&
        (offset == 0 || !(TokenCharacter(code[offset - 1]) || code[offset - 1] == '.')) &&
        (offset + length == source.Length || !TokenCharacter(code[offset + length]));

    private static string Mask(string source) => NonCode.Replace(source, match =>
        new string(match.Value.Select(character => character is '\r' or '\n' ? character : ' ').ToArray()));

    private static int EndOfBlock(string code, int start)
    {
        int depth = 1;
        for (int i = start; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            if (code[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }
}
