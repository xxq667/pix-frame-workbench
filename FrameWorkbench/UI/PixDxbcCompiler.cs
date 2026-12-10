using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal static class PixDxbcCompiler
{
    private static readonly string[] InterfaceChunks = ["RDEF", "ISGN", "ISG1", "OSGN", "OSG1", "OSG5", "PCSG", "PSG1", "RTS0"];
    private static readonly string[] StageNames = ["ps", "vs", "gs", "hs", "ds", "cs"];
    private const uint DebugInfoFlags = 1u | (1u << 22) | (1u << 23);

    internal static string? CapturedProfile(byte[] bytecode)
    {
        try
        {
            var chunks = ReadChunks(bytecode);
            if (!chunks.TryGetValue("DXIL", out var header))
                return Profile(bytecode);
            if (header.Length < 24)
                return null;
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Span);
            uint stage = version >> 16;
            string? prefix = stage < StageNames.Length ? StageNames[stage] : stage switch
            {
                6 => "lib", 13 => "ms", 14 => "as", _ => null,
            };
            return prefix == null ? null : $"{prefix}_{(version >> 4) & 15}_{version & 15}";
        }
        catch (InvalidDataException) { return null; }
    }

    internal static string Profile(byte[] bytecode)
    {
        var program = ReadChunks(bytecode);
        if (!program.TryGetValue("SHEX", out var header) && !program.TryGetValue("SHDR", out header) || header.Length < 4)
            throw new InvalidDataException("当前工作区编译支持 PIX 捕获的 DXBC Shader Model 5。");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Span);
        uint stage = version >> 16, major = (version >> 4) & 15, minor = version & 15;
        if (stage >= StageNames.Length || major != 5 || minor > 1)
            throw new InvalidDataException("当前工作区编译支持 DXBC SM 5.0 和 5.1 的 PS、VS、GS、HS、DS、CS。");
        return $"{StageNames[stage]}_{major}_{minor}";
    }

    internal static (byte[]? Bytecode, string Diagnostics, bool InterfaceMatches) Compile(
        byte[] original, string entryPoint, string source)
    {
        string profile = Profile(original);
        if (!Regex.IsMatch(entryPoint, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("请提供合法的 HLSL 入口函数名。");
        byte[] utf8 = new UTF8Encoding(false, true).GetBytes(source);
        var before = ReadChunks(original);
        int hr = D3DCompile(utf8, (nuint)utf8.Length, "candidate.hlsl", 0, 0, entryPoint, profile, 0, 0, out var output, out var errors);
        try
        {
            string diagnostics = errors == null ? "" : FrameFlowText.Limit(Encoding.UTF8.GetString(ReadBlob(errors)).TrimEnd('\0'), 3500);
            if (hr < 0 || output == null)
                return (null, string.IsNullOrWhiteSpace(diagnostics) ? $"D3DCompile 0x{hr:X8}" : diagnostics, false);
            byte[] candidate = ReadBlob(output);
            var after = ReadChunks(candidate);
            bool same = before.ContainsKey("RDEF") && after.ContainsKey("RDEF") && Profile(candidate) == profile &&
                InterfaceChunks.All(name => SignatureMatches(name, before, after));
            return (candidate, diagnostics, same);
        }
        finally
        {
            if (output != null) Marshal.ReleaseComObject(output);
            if (errors != null) Marshal.ReleaseComObject(errors);
        }
    }

    internal static bool MatchesCompiledCode(byte[] candidate, byte[] replay)
    {
        var before = ReadChunks(candidate);
        var after = ReadChunks(replay);
        var instructionChunk = before.ContainsKey("SHEX") ? "SHEX" : "SHDR";
        return before.ContainsKey(instructionChunk) && SignatureMatches(instructionChunk, before, after) &&
            InterfaceChunks.All(name => SignatureMatches(name, before, after));
    }

    private static bool SignatureMatches(string name, Dictionary<string, ReadOnlyMemory<byte>> before,
        Dictionary<string, ReadOnlyMemory<byte>> after)
    {
        bool hasBefore = before.TryGetValue(name, out var left);
        bool hasAfter = after.TryGetValue(name, out var right);
        if (hasBefore != hasAfter || left.Length != right.Length)
            return false;
        if (name != "RDEF" || left.Length < 24)
            return left.Span.SequenceEqual(right.Span);
        // The RDEF compiler-flags field includes symbol generation options.
        return left.Span[..20].SequenceEqual(right.Span[..20])
            && left.Span[24..].SequenceEqual(right.Span[24..])
            && ((BinaryPrimitives.ReadUInt32LittleEndian(left.Span[20..]) ^
                BinaryPrimitives.ReadUInt32LittleEndian(right.Span[20..])) & ~DebugInfoFlags) == 0;
    }

    internal static Dictionary<string, ReadOnlyMemory<byte>> ReadChunks(byte[] bytes)
    {
        var data = bytes.AsSpan();
        if (data.Length < 32 || !data[..4].SequenceEqual("DXBC"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[24..]) != (uint)data.Length)
            throw new InvalidDataException("PIX 未提供完整的 DXBC 容器。");
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);
        if (count > (data.Length - 32) / 4)
            throw new InvalidDataException("DXBC 区块目录不完整。");
        var chunks = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data[(32 + i * 4)..]);
            if (offset > data.Length - 8 || offset < 32 + 4 * count)
                throw new InvalidDataException("DXBC 区块偏移无效。");
            var part = data[(int)offset..];
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(part[4..]);
            if (length > part.Length - 8)
                throw new InvalidDataException("DXBC 区块长度无效。");
            string name = Encoding.ASCII.GetString(part[..4]);
            if (!chunks.TryAdd(name, bytes.AsMemory((int)offset + 8, (int)length)))
                throw new InvalidDataException("DXBC 容器有重复区块。");
        }
        return chunks;
    }

    private static byte[] ReadBlob(ID3DBlob blob)
    {
        var bytes = new byte[checked((int)blob.GetBufferSize())];
        Marshal.Copy(blob.GetBufferPointer(), bytes, 0, bytes.Length);
        return bytes;
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(byte[] source, nuint length, string sourceName, nint defines, nint include,
        string entryPoint, string profile, uint flags, uint extraFlags, out ID3DBlob? code, out ID3DBlob? errors);

    [ComImport, Guid("8BA5FB08-5195-40E2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig] nint GetBufferPointer();
        [PreserveSig] nuint GetBufferSize();
    }
}
