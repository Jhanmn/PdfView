using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using PdfViewer.Core.Filters;
using PdfViewer.Core.Text;

namespace PdfViewer.Core.Objects;

/// <summary>Resolves indirect references (implemented by the cross-reference table).</summary>
public interface IPdfObjectResolver
{
    PdfObject? Resolve(PdfReference reference);
}

/// <summary>Base class of all PDF objects (ISO 32000-1, 7.3).</summary>
public abstract class PdfObject
{
    private protected PdfObject() { }
}

public sealed class PdfNull : PdfObject
{
    public static readonly PdfNull Instance = new();
    private PdfNull() { }
    public override string ToString() => "null";
}

public sealed class PdfBoolean : PdfObject
{
    public static readonly PdfBoolean True = new(true);
    public static readonly PdfBoolean False = new(false);
    private PdfBoolean(bool value) => Value = value;
    public bool Value { get; }
    public static PdfBoolean Get(bool value) => value ? True : False;
    public override string ToString() => Value ? "true" : "false";
}

/// <summary>Integer or real number. Like pdf.js, integer-ness is a property of the value.</summary>
public sealed class PdfNumber : PdfObject
{
    private const int CacheMin = -16, CacheMax = 1024;
    private static readonly PdfNumber[] s_cache = CreateCache();

    private PdfNumber(double value) => Value = value;

    public double Value { get; }
    public bool IsInteger => Value == Math.Floor(Value) && Math.Abs(Value) < 9.2e18;
    public int IntValue => Value >= int.MaxValue ? int.MaxValue : Value <= int.MinValue ? int.MinValue : (int)Value;
    public long LongValue => (long)Value;

    public static PdfNumber Get(double value)
    {
        if (value >= CacheMin && value <= CacheMax && value == Math.Floor(value))
            return s_cache[(int)value - CacheMin];
        return new PdfNumber(value);
    }

    private static PdfNumber[] CreateCache()
    {
        var cache = new PdfNumber[CacheMax - CacheMin + 1];
        for (int i = 0; i < cache.Length; i++) cache[i] = new PdfNumber(i + CacheMin);
        return cache;
    }

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Literal or hexadecimal string; stores raw bytes.</summary>
public sealed class PdfString : PdfObject
{
    public PdfString(byte[] bytes, bool isHex = false)
    {
        Bytes = bytes;
        IsHex = isHex;
    }

    public byte[] Bytes { get; }
    public bool IsHex { get; }

    /// <summary>Decodes a PDF text string (UTF-16BE/UTF-8 with BOM, otherwise PDFDocEncoding).</summary>
    public string ToText() => PdfDocEncoding.DecodeTextString(Bytes);

    /// <summary>Interprets each byte as one character (byte strings, e.g. file IDs, names in destinations).</summary>
    public string ToLatin1() => Encoding.Latin1.GetString(Bytes);

    public override string ToString() => "(" + ToText() + ")";
}

/// <summary>Interned PDF name.</summary>
public sealed partial class PdfName : PdfObject, IEquatable<PdfName>
{
    private const int MaxInterned = 200_000;
    private static class Table
    {
        public static readonly ConcurrentDictionary<string, PdfName> Names = new(StringComparer.Ordinal);
        public static readonly ConcurrentDictionary<string, PdfName>.AlternateLookup<ReadOnlySpan<char>> Lookup = Names.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    private readonly int _hash;

    private PdfName(string value)
    {
        Value = value;
        _hash = StringComparer.Ordinal.GetHashCode(value);
    }

    public string Value { get; }

    public static PdfName Get(string value)
    {
        if (Table.Names.TryGetValue(value, out var name)) return name;
        if (Table.Names.Count >= MaxInterned) return new PdfName(value);
        return Table.Names.GetOrAdd(value, static v => new PdfName(v));
    }

    public static PdfName Get(ReadOnlySpan<char> value)
    {
        if (Table.Lookup.TryGetValue(value, out var name)) return name;
        return Get(value.ToString());
    }

    public bool Equals(PdfName? other) => ReferenceEquals(this, other) || (other is not null && other._hash == _hash && other.Value == Value);
    public override bool Equals(object? obj) => obj is PdfName n && Equals(n);
    public override int GetHashCode() => _hash;
    public static bool operator ==(PdfName? a, PdfName? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(PdfName? a, PdfName? b) => !(a == b);
    public override string ToString() => "/" + Value;
}

/// <summary>Bare keyword token (content-stream operators, obj, endobj, R, ...). Called "Cmd" in pdf.js.</summary>
public sealed class PdfKeyword : PdfObject
{
    private static readonly ConcurrentDictionary<string, PdfKeyword> s_keywords = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, PdfKeyword>.AlternateLookup<ReadOnlySpan<char>> s_lookup =
        s_keywords.GetAlternateLookup<ReadOnlySpan<char>>();

    internal static readonly PdfKeyword Eof = new("<EOF>");
    public static readonly PdfKeyword ArrayStart = Get("["), ArrayEnd = Get("]"), DictStart = Get("<<"), DictEnd = Get(">>");
    public static readonly PdfKeyword BraceStart = Get("{"), BraceEnd = Get("}");
    public static readonly PdfKeyword R = Get("R"), Obj = Get("obj"), EndObj = Get("endobj"), Stream = Get("stream"), EndStream = Get("endstream");
    public static readonly PdfKeyword XRef = Get("xref"), Trailer = Get("trailer"), StartXRef = Get("startxref");
    public static readonly PdfKeyword BI = Get("BI"), ID = Get("ID"), EI = Get("EI");

    private PdfKeyword(string value) => Value = value;

    public string Value { get; }

    public static PdfKeyword Get(string value) => s_keywords.GetOrAdd(value, static v => new PdfKeyword(v));

    public static PdfKeyword Get(ReadOnlySpan<char> value)
    {
        if (s_lookup.TryGetValue(value, out var kw)) return kw;
        return value.Length <= 16 ? Get(value.ToString()) : new PdfKeyword(value.ToString());
    }

    public override string ToString() => Value;
}

public sealed class PdfReference : PdfObject, IEquatable<PdfReference>
{
    public PdfReference(int objectNumber, int generation)
    {
        ObjectNumber = objectNumber;
        Generation = generation;
    }

    public int ObjectNumber { get; }
    public int Generation { get; }

    public bool Equals(PdfReference? other) => other is not null && other.ObjectNumber == ObjectNumber && other.Generation == Generation;
    public override bool Equals(object? obj) => obj is PdfReference r && Equals(r);
    public override int GetHashCode() => HashCode.Combine(ObjectNumber, Generation);
    public override string ToString() => $"{ObjectNumber} {Generation} R";
}

public sealed class PdfArray : PdfObject, IReadOnlyList<PdfObject>
{
    private readonly List<PdfObject> _items;

    public PdfArray() => _items = [];
    public PdfArray(IEnumerable<PdfObject> items) => _items = [.. items];
    internal PdfArray(List<PdfObject> items, IPdfObjectResolver? resolver)
    {
        _items = items;
        Resolver = resolver;
    }

    public IPdfObjectResolver? Resolver { get; internal set; }
    public int Count => _items.Count;

    /// <summary>Returns the element with indirect references resolved (never a <see cref="PdfReference"/>).</summary>
    public PdfObject this[int index] => PdfObjectExtensions.ResolveWith(_items[index], Resolver) ?? PdfNull.Instance;

    public PdfObject GetRaw(int index) => _items[index];
    public void Add(PdfObject item) => _items.Add(item);

    public double GetNumber(int index, double defaultValue = 0) =>
        index < _items.Count && this[index] is PdfNumber n ? n.Value : defaultValue;

    public int GetInt(int index, int defaultValue = 0) =>
        index < _items.Count && this[index] is PdfNumber n ? n.IntValue : defaultValue;

    public double[] ToDoubleArray()
    {
        var result = new double[_items.Count];
        for (int i = 0; i < result.Length; i++) result[i] = GetNumber(i);
        return result;
    }

    public IEnumerator<PdfObject> GetEnumerator()
    {
        for (int i = 0; i < _items.Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public override string ToString() => "[" + string.Join(" ", _items) + "]";
}

public sealed class PdfDictionary : PdfObject, IEnumerable<KeyValuePair<PdfName, PdfObject>>
{
    private readonly Dictionary<PdfName, PdfObject> _entries;

    public PdfDictionary() => _entries = [];
    internal PdfDictionary(IPdfObjectResolver? resolver)
    {
        _entries = [];
        Resolver = resolver;
    }

    public IPdfObjectResolver? Resolver { get; internal set; }

    /// <summary>The indirect reference this dictionary was loaded from (if any); used as a cache key.</summary>
    public PdfReference? ObjectId { get; internal set; }

    public int Count => _entries.Count;
    public IEnumerable<PdfName> Keys => _entries.Keys;

    public bool ContainsKey(PdfName key) => _entries.ContainsKey(key);

    public PdfObject? GetRaw(PdfName key) => _entries.TryGetValue(key, out var v) ? v : null;

    /// <summary>Returns the resolved value or null when missing / null.</summary>
    public PdfObject? Get(PdfName key)
    {
        if (!_entries.TryGetValue(key, out var value)) return null;
        var resolved = PdfObjectExtensions.ResolveWith(value, Resolver);
        return resolved is PdfNull ? null : resolved;
    }

    /// <summary>Lookup with an abbreviated alternative key (inline images, filters).</summary>
    public PdfObject? Get(PdfName key, PdfName alternative) => Get(key) ?? Get(alternative);

    public T? Get<T>(PdfName key) where T : PdfObject => Get(key) as T;

    public double GetNumber(PdfName key, double defaultValue = 0) => Get(key) is PdfNumber n ? n.Value : defaultValue;
    public int GetInt(PdfName key, int defaultValue = 0) => Get(key) is PdfNumber n ? n.IntValue : defaultValue;
    public bool GetBool(PdfName key, bool defaultValue = false) => Get(key) is PdfBoolean b ? b.Value : defaultValue;
    public PdfName? GetName(PdfName key) => Get(key) as PdfName;
    public PdfArray? GetArray(PdfName key) => Get(key) as PdfArray;
    public PdfDictionary? GetDictionary(PdfName key) => Get(key) as PdfDictionary;
    public PdfStream? GetStream(PdfName key) => Get(key) as PdfStream;
    public string? GetText(PdfName key) => Get(key) is PdfString s ? s.ToText() : null;

    /// <summary>Returns a dictionary for both plain dictionaries and stream dictionaries.</summary>
    public PdfDictionary? GetDictionaryOrStreamDictionary(PdfName key) => Get(key) switch
    {
        PdfDictionary d => d,
        PdfStream s => s.Dictionary,
        _ => null,
    };

    public void Set(PdfName key, PdfObject value) => _entries[key] = value;
    public bool Remove(PdfName key) => _entries.Remove(key);

    public IEnumerator<KeyValuePair<PdfName, PdfObject>> GetEnumerator() => _entries.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString()
    {
        var sb = new StringBuilder("<<");
        foreach (var (k, v) in _entries) sb.Append(' ').Append(k).Append(' ').Append(v);
        return sb.Append(" >>").ToString();
    }
}

/// <summary>A stream object: dictionary plus (possibly encrypted and encoded) data.</summary>
public sealed class PdfStream : PdfObject
{
    private readonly Func<byte[], byte[]>? _decryptor;

    internal PdfStream(PdfDictionary dictionary, ReadOnlyMemory<byte> rawData, Func<byte[], byte[]>? decryptor = null)
    {
        Dictionary = dictionary;
        RawData = rawData;
        _decryptor = decryptor;
    }

    public PdfStream(PdfDictionary dictionary, byte[] data) : this(dictionary, data.AsMemory()) { }

    public PdfDictionary Dictionary { get; }

    /// <summary>Encoded bytes exactly as stored in the file (still encrypted if the file is encrypted).</summary>
    internal ReadOnlyMemory<byte> RawData { get; }

    /// <summary>Decrypted but still encoded bytes.</summary>
    public byte[] GetEncodedData()
    {
        var raw = RawData.ToArray();
        return _decryptor is null ? raw : _decryptor(raw);
    }

    /// <summary>Fully decoded data (all filters applied).</summary>
    public byte[] GetData() => StreamDecoder.Decode(this);

    public override string ToString() => Dictionary + " stream";
}

public static class PdfObjectExtensions
{
    internal static PdfObject? ResolveWith(PdfObject? obj, IPdfObjectResolver? resolver)
    {
        for (int depth = 0; obj is PdfReference r && depth < 32; depth++)
        {
            if (resolver is null) return null;
            obj = resolver.Resolve(r);
        }
        return obj is PdfReference ? null : obj;
    }

    public static double AsNumber(this PdfObject? obj, double defaultValue = 0) => obj is PdfNumber n ? n.Value : defaultValue;
    public static int AsInt(this PdfObject? obj, int defaultValue = 0) => obj is PdfNumber n ? n.IntValue : defaultValue;

    /// <summary>Returns the dictionary of a dictionary or stream object.</summary>
    public static PdfDictionary? AsDictionary(this PdfObject? obj) => obj switch
    {
        PdfDictionary d => d,
        PdfStream s => s.Dictionary,
        _ => null,
    };
}
