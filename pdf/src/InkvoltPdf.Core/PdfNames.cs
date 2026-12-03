using System.Runtime.CompilerServices;
using System.Text;

namespace InkvoltPdf.Core;

/// <summary>Which PDF names a file's raw bytes mention, read in chunks (a gigabyte never sits in memory).</summary>
internal static class PdfNames
{
    /// <summary>
    /// The <paramref name="names"/> ("/Annots", ...) the file's bytes contain, each matched as the start of a name ("/Annots"
    /// is also found in "/AnnotsX", and by chance in compressed data): a name not returned appears nowhere in the file
    /// outside compressed streams. A name written with #xx escapes ("/Ann#6Fts") is read as it means.
    /// </summary>
    public static HashSet<string> Scan(string path, IReadOnlyList<string> names)
    {
        var found = new HashSet<string>();
        var keys = Keys(names);
        var longest = Longest(keys);
        var buffer = new byte[(1 << 20) + longest];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var carry = 0;
        while (true)
        {
            var read = file.Read(buffer, carry, buffer.Length - carry);
            var length = carry + read;
            // Names starting before the limit are whole in the buffer now; the rest wait for the next chunk.
            var limit = read == 0 ? length : Math.Max(0, length - (longest - 1));
            Find(buffer.AsSpan(0, length), limit, keys, names, found);
            if (read == 0 || found.Count == names.Count) return found;
            carry = length - limit;
            buffer.AsSpan(limit, carry).CopyTo(buffer);
        }
    }

    /// <summary><see cref="Scan(string, IReadOnlyList{string})"/> over bytes held in memory.</summary>
    public static HashSet<string> Scan(ReadOnlySpan<byte> data, IReadOnlyList<string> names)
    {
        var found = new HashSet<string>();
        Find(data, data.Length, Keys(names), names, found);
        return found;
    }

    private static readonly ConditionalWeakTable<byte[], HashSet<string>> Scanned = [];

    /// <summary>
    /// <see cref="Scan(ReadOnlySpan{byte}, IReadOnlyList{string})"/> of <see cref="DocumentSession.ScannedNames"/> in
    /// <paramref name="data"/>, once per byte array (a document's content is never changed in place).
    /// </summary>
    public static HashSet<string> ScanOnce(byte[] data) => Scanned.GetValue(data, d => Scan(d, DocumentSession.ScannedNames));

    /// <summary>
    /// False only when <paramref name="names"/> (the result of a scan) say the bytes never mention <paramref name="name"/>
    /// and keep no compressed objects (an object stream hides every name, except the trailer's /Encrypt).
    /// </summary>
    public static bool MayContain(HashSet<string> names, string name) =>
        names.Contains(name) || (name != "/Encrypt" && names.Contains("/ObjStm"));

    private static byte[][] Keys(IReadOnlyList<string> names) => [.. names.Select(n => Encoding.ASCII.GetBytes(n))];

    /// <summary>The longest a key can be written: each byte after the slash as #xx.</summary>
    private static int Longest(byte[][] keys) => keys.Max(k => 1 + 3 * (k.Length - 1));

    /// <summary>Adds to <paramref name="found"/> the names starting before <paramref name="limit"/> (whole in <paramref name="span"/>).</summary>
    private static void Find(ReadOnlySpan<byte> span, int limit, byte[][] keys, IReadOnlyList<string> names, HashSet<string> found)
    {
        for (var i = 0; i < limit; i++)
        {
            var k = span[i..limit].IndexOf((byte)'/');
            if (k < 0) break;
            i += k;
            var rest = span[i..];
            for (var n = 0; n < keys.Length; n++)
                if (rest.Length > 1 && rest[1] == keys[n][1] && rest.StartsWith(keys[n])) found.Add(names[n]);
            if (Escaped(rest, keys) is { } decoded)
                for (var n = 0; n < keys.Length; n++)
                    if (decoded.AsSpan().StartsWith(keys[n])) found.Add(names[n]);
        }
    }

    /// <summary>
    /// The name at the start of <paramref name="rest"/> decoded, when it holds a #xx escape within the length of the
    /// longest key; null otherwise (most names: nothing to decode).
    /// </summary>
    private static byte[]? Escaped(ReadOnlySpan<byte> rest, byte[][] keys)
    {
        var most = 0;
        foreach (var key in keys) most = Math.Max(most, key.Length);
        var hash = -1;
        for (var j = 1; j < rest.Length && j < 3 * most && !IsDelimiterOrSpace(rest[j]); j++)
            if (rest[j] == '#')
            {
                hash = j;
                break;
            }
        if (hash < 0) return null; // the usual case: nothing escaped, nothing allocated
        var decoded = new List<byte>(most) { (byte)'/' };
        var escaped = false;
        for (var j = 1; j < rest.Length && decoded.Count < most; j++)
        {
            var b = rest[j];
            if (IsDelimiterOrSpace(b)) break;
            if (b == '#' && j + 2 < rest.Length && Hex(rest[j + 1]) is { } hi && Hex(rest[j + 2]) is { } lo)
            {
                decoded.Add((byte)(hi << 4 | lo));
                escaped = true;
                j += 2;
            }
            else
            {
                decoded.Add(b);
            }
        }
        return escaped ? [.. decoded] : null;
    }

    private static bool IsDelimiterOrSpace(byte b) =>
        b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\f' or 0 or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>'
            or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    private static int? Hex(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => null,
    };
}
