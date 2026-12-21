using PdfViewer.Core.Objects;
using PdfViewer.Core.Security;

namespace PdfViewer.Core.Parsing;

internal sealed class XRefEntryException(string message) : PdfFormatException(message);

/// <summary>
/// Cross-reference table: classic tables, cross-reference streams, hybrid files, object streams,
/// encryption and a full-file recovery scan (port of pdf.js core/xref.js). Thread-safe.
/// </summary>
internal sealed class XRef : IPdfObjectResolver
{
    private struct Entry
    {
        public long Offset;
        public int Gen;
        public byte Type; // 0 = unset/free, 1 = uncompressed, 2 = in object stream
    }

    private readonly byte[] _data;
    private readonly int _start;
    private readonly object _sync = new();
    private readonly Dictionary<int, PdfObject> _cache = [];
    private readonly HashSet<int> _pending = [];
    private readonly HashSet<long> _xrefStms = [];
    private Entry[] _entries = new Entry[64];
    private PdfDictionary? _topDict;
    private bool _recovered;
    private string? _password;

    private XRef(byte[] data)
    {
        _data = data;
        _start = FindHeader(data);
    }

    public byte[] Data => _data;
    public PdfDictionary Trailer { get; private set; } = null!;
    public PdfDictionary Root { get; private set; } = null!;
    public SecurityHandler? Security { get; private set; }
    public bool IsRecovered => _recovered;
    public string Version { get; private set; } = "1.4";

    public static XRef Open(byte[] data, string? password, bool forceRecovery = false)
    {
        if (!forceRecovery)
        {
            try
            {
                var xref = new XRef(data) { _password = password };
                xref.Parse(recoveryMode: false);
                return xref;
            }
            catch (PdfPasswordException)
            {
                throw;
            }
            catch (Exception)
            {
                // fall through to recovery
            }
        }
        var recovered = new XRef(data) { _password = password, _recovered = true };
        recovered.Parse(recoveryMode: true);
        return recovered;
    }

    private static int FindHeader(byte[] data)
    {
        var span = data.AsSpan(0, Math.Min(data.Length, 1024));
        int idx = span.IndexOf("%PDF-"u8);
        return idx < 0 ? 0 : idx;
    }

    private void Parse(bool recoveryMode)
    {
        if (_data.Length - _start > 8 && _data.AsSpan(_start).StartsWith("%PDF-"u8))
        {
            int p = _start + 5, e = p;
            while (e < _data.Length && e < p + 4 && (char.IsAsciiDigit((char)_data[e]) || _data[e] == '.')) e++;
            if (e > p) Version = System.Text.Encoding.ASCII.GetString(_data, p, e - p);
        }

        var trailer = recoveryMode ? IndexObjects() : ReadXRef(FindStartXRef(), recoveryMode: false)
            ?? throw new PdfFormatException("Invalid cross-reference table");
        trailer.Resolver = this;
        Trailer = trailer;

        if (trailer.Get(PdfName.Encrypt) is PdfDictionary encrypt)
        {
            var fileId = trailer.GetArray(PdfName.ID) is { Count: > 0 } ids && ids[0] is PdfString id ? id.Bytes : [];
            Security = new SecurityHandler(encrypt, fileId, _password);
            lock (_sync) _cache.Clear();
        }

        if (trailer.Get(PdfName.Root) is PdfDictionary root && root.Get(PdfName.Pages) is PdfDictionary)
        {
            Root = root;
            return;
        }
        throw new PdfFormatException("Invalid Root reference");
    }

    private int FindStartXRef()
    {
        var span = _data.AsSpan();
        int searchFrom = Math.Max(0, span.Length - 4096);
        int idx = span[searchFrom..].LastIndexOf("startxref"u8);
        if (idx < 0)
        {
            idx = span.LastIndexOf("startxref"u8);
            if (idx < 0) return 0;
        }
        else idx += searchFrom;
        int p = idx + 9;
        while (p < span.Length && Lexer.IsWhiteSpace(span[p])) p++;
        long value = 0;
        while (p < span.Length && char.IsAsciiDigit((char)span[p])) value = value * 10 + (span[p++] - '0');
        return value > int.MaxValue ? 0 : (int)value;
    }

    private PdfDictionary? ReadXRef(int startXRef, bool recoveryMode)
    {
        var queue = new Queue<long>();
        queue.Enqueue(startXRef);
        var parsed = new HashSet<long>();
        while (queue.Count > 0)
        {
            long offset = queue.Dequeue();
            if (!parsed.Add(offset)) continue;
            try
            {
                long pos = offset + _start;
                if (pos < 0 || pos >= _data.Length) continue;
                var parser = new Parser(new Lexer(_data, (int)pos), this, allowStreams: true);
                var obj = parser.GetObject();
                PdfDictionary dict;
                if (ReferenceEquals(obj, PdfKeyword.XRef))
                {
                    dict = ReadXRefTable(parser);
                    _topDict ??= dict;
                    if (dict.GetRaw(PdfName.XRefStm) is PdfNumber stm && stm.IsInteger && _xrefStms.Add(stm.LongValue))
                        queue.Enqueue(stm.LongValue);
                }
                else if (obj is PdfNumber num && num.IsInteger)
                {
                    if (parser.GetObject() is not PdfNumber || !ReferenceEquals(parser.GetObject(), PdfKeyword.Obj) || parser.GetObject() is not PdfStream stream)
                        throw new PdfFormatException("Invalid XRef stream");
                    dict = ReadXRefStream(stream);
                    _topDict ??= dict;
                }
                else
                {
                    throw new PdfFormatException("Invalid XRef stream header");
                }

                switch (dict.GetRaw(PdfName.Prev))
                {
                    case PdfNumber prev when prev.IsInteger:
                        queue.Enqueue(prev.LongValue);
                        break;
                    case PdfReference prevRef:
                        queue.Enqueue(prevRef.ObjectNumber);
                        break;
                }
            }
            catch (PdfFormatException) when (recoveryMode || _topDict is not null)
            {
                // ignore broken sections like pdf.js
            }
        }
        return _topDict;
    }

    private void SetEntry(int num, Entry entry, bool overwrite = false)
    {
        if (num < 0 || num > 10_000_000) return;
        if (num >= _entries.Length) Array.Resize(ref _entries, Math.Max(num + 1, _entries.Length * 2));
        if (overwrite || _entries[num].Type == 0)
            _entries[num] = entry;
    }

    private PdfDictionary ReadXRefTable(Parser parser)
    {
        while (true)
        {
            var obj = parser.GetObject();
            if (ReferenceEquals(obj, PdfKeyword.Trailer)) break;
            if (obj is not PdfNumber firstNum || parser.GetObject() is not PdfNumber countNum)
                throw new PdfFormatException("Invalid XRef table: wrong types in subsection header");
            int first = firstNum.IntValue, count = countNum.IntValue;
            for (int i = 0; i < count; i++)
            {
                var offset = parser.GetObject();
                var gen = parser.GetObject();
                var type = parser.GetObject() as PdfKeyword;
                bool free = type?.Value == "f", used = type?.Value == "n";
                if (offset is not PdfNumber o || gen is not PdfNumber g || !(free || used))
                    throw new PdfFormatException($"Invalid entry in XRef subsection: {first}, {count}");
                if (i == 0 && free && first == 1) first = 0;
                int num = i + first;
                SetEntry(num, new Entry { Offset = o.LongValue, Gen = g.IntValue, Type = free ? (byte)255 : (byte)1 });
            }
        }
        if (parser.GetObject() is not PdfDictionary trailer)
            throw new PdfFormatException("Invalid XRef table: could not parse trailer dictionary");
        return trailer;
    }

    private PdfDictionary ReadXRefStream(PdfStream stream)
    {
        var dict = stream.Dictionary;
        var w = dict.GetArray(PdfName.W) ?? throw new PdfFormatException("Missing /W in XRef stream");
        int w0 = w.GetInt(0), w1 = w.GetInt(1), w2 = w.GetInt(2);
        var index = dict.GetArray(PdfName.Index);
        var ranges = new List<(int First, int Count)>();
        if (index is not null)
            for (int i = 0; i + 1 < index.Count; i += 2) ranges.Add((index.GetInt(i), index.GetInt(i + 1)));
        else
            ranges.Add((0, dict.GetInt(PdfName.Size)));

        var data = Filters.StreamDecoder.Decode(stream);
        int pos = 0;
        foreach (var (first, n) in ranges)
        {
            for (int i = 0; i < n; i++)
            {
                if (pos + w0 + w1 + w2 > data.Length) return dict;
                int type = 0;
                long offset = 0;
                int generation = 0;
                for (int j = 0; j < w0; j++) type = (type << 8) | data[pos++];
                if (w0 == 0) type = 1;
                for (int j = 0; j < w1; j++) offset = (offset << 8) | data[pos++];
                for (int j = 0; j < w2; j++) generation = (generation << 8) | data[pos++];
                switch (type)
                {
                    case 0: SetEntry(first + i, new Entry { Offset = offset, Gen = generation, Type = 255 }); break;
                    case 1: SetEntry(first + i, new Entry { Offset = offset, Gen = generation, Type = 1 }); break;
                    case 2: SetEntry(first + i, new Entry { Offset = offset, Gen = generation, Type = 2 }); break;
                }
            }
        }
        return dict;
    }

    public PdfObject? Resolve(PdfReference reference) => Fetch(reference.ObjectNumber, reference.Generation);

    public PdfObject? Fetch(PdfReference reference, bool suppressEncryption = false) =>
        Fetch(reference.ObjectNumber, reference.Generation, suppressEncryption);

    public PdfObject? Fetch(int num, int gen, bool suppressEncryption = false)
    {
        lock (_sync)
        {
            if (_cache.TryGetValue(num, out var cached)) return cached;
            if (num < 0 || num >= _entries.Length) return null;
            var entry = _entries[num];
            if (entry.Type is not (1 or 2)) return null;
            if (!_pending.Add(num)) return null; // circular reference
            try
            {
                var obj = entry.Type == 1 ? FetchUncompressed(num, gen, entry, suppressEncryption) : FetchCompressed(num, entry);
                if (obj is PdfDictionary d) d.ObjectId ??= new PdfReference(num, gen);
                else if (obj is PdfStream s) s.Dictionary.ObjectId ??= new PdfReference(num, gen);
                if (obj is not null && !suppressEncryption) _cache[num] = obj;
                return obj;
            }
            catch (Exception ex) when (!_recovered && ex is not PdfPasswordException && ex is not OperationCanceledException)
            {
                _pending.Remove(num);
                RecoverEntries();
                return Fetch(num, gen, suppressEncryption);
            }
            catch (Exception ex) when (ex is not PdfPasswordException && ex is not OperationCanceledException)
            {
                return null;
            }
            finally
            {
                _pending.Remove(num);
            }
        }
    }

    private PdfObject? FetchUncompressed(int num, int gen, Entry entry, bool suppressEncryption)
    {
        long pos = entry.Offset + _start;
        if (pos < 0 || pos >= _data.Length) throw new XRefEntryException($"Bad offset for object {num}");
        var parser = new Parser(new Lexer(_data, (int)pos), this, allowStreams: true);
        var obj1 = parser.GetObject();
        var obj2 = parser.GetObject();
        var obj3 = parser.GetObject();
        if (obj1 is not PdfNumber n1 || n1.IntValue != num || obj2 is not PdfNumber n2 || !ReferenceEquals(obj3, PdfKeyword.Obj))
            throw new XRefEntryException($"Bad (uncompressed) XRef entry: {num} {gen} R");
        int actualGen = n2.IntValue;
        var cipher = Security is not null && !suppressEncryption ? Security.CreateCipherTransform(num, actualGen) : null;
        return parser.GetObject(cipher);
    }

    private PdfObject? FetchCompressed(int num, Entry entry)
    {
        int streamNum = (int)entry.Offset;
        if (Fetch(streamNum, 0) is not PdfStream stream) throw new XRefEntryException("Bad ObjStm stream");
        int first = stream.Dictionary.GetInt(PdfName.First, -1);
        int n = stream.Dictionary.GetInt(PdfName.N, -1);
        if (first < 0 || n < 0) throw new PdfFormatException("Invalid First/N in ObjStm");
        var data = stream.GetData();
        var parser = new Parser(new Lexer(data), this, allowStreams: true);
        var nums = new int[n];
        var offsets = new int[n];
        for (int i = 0; i < n; i++)
        {
            if (parser.GetObject() is not PdfNumber on || parser.GetObject() is not PdfNumber oo)
                throw new PdfFormatException("Invalid ObjStm header");
            nums[i] = on.IntValue;
            offsets[i] = oo.IntValue;
        }
        PdfObject? result = null;
        for (int i = 0; i < n; i++)
        {
            int start = first + offsets[i];
            int end = i < n - 1 ? first + offsets[i + 1] : data.Length;
            if (start < 0 || start > data.Length) continue;
            PdfObject obj;
            try
            {
                obj = new Parser(new Lexer(data, start, end <= start ? data.Length : Math.Min(end, data.Length)), this, allowStreams: true).GetObject();
            }
            catch (Exception ex) when (ex is not PdfPasswordException && ex is not OperationCanceledException)
            {
                continue;
            }
            int objNum = nums[i];
            if (objNum >= 0 && objNum < _entries.Length && _entries[objNum].Type == 2 && _entries[objNum].Offset == streamNum && _entries[objNum].Gen == i)
            {
                if (obj is PdfDictionary od) od.ObjectId ??= new PdfReference(objNum, 0);
                _cache[objNum] = obj;
            }
            if (i == entry.Gen) result = obj;
        }
        if (result is null)
        {
            // Some writers store a wrong index: fall back to a lookup by object number.
            int idx = Array.IndexOf(nums, num);
            if (idx >= 0 && _cache.TryGetValue(num, out var byNum)) result = byNum;
            if (result is null) throw new XRefEntryException($"Bad (compressed) XRef entry: {num}");
        }
        return result;
    }

    /// <summary>Re-scans the whole file after a broken entry was hit (pdf.js reparses in recovery mode).</summary>
    private void RecoverEntries()
    {
        _recovered = true;
        _cache.Clear();
        var oldTop = _topDict;
        _entries = new Entry[Math.Max(64, _entries.Length)];
        _topDict = null;
        try
        {
            IndexObjects();
        }
        catch (PdfFormatException)
        {
        }
        _topDict ??= oldTop;
    }

    // ------------------------------------------------------------------ recovery scan (pdf.js indexObjects)

    private PdfDictionary IndexObjects()
    {
        var data = _data;
        int length = data.Length;
        int position = _start;
        var trailers = new List<int>();
        var xrefStms = new List<int>();

        while (position < length)
        {
            byte ch = data[position];
            if (ch is 0x09 or 0x0A or 0x0D or 0x20)
            {
                position++;
                continue;
            }
            if (ch == 0x25)
            {
                do position++; while (position < length && data[position] != 0x0A && data[position] != 0x0D);
                continue;
            }
            int tokenEnd = position;
            while (tokenEnd < length && data[tokenEnd] != 0x0A && data[tokenEnd] != 0x0D && data[tokenEnd] != 0x3C) tokenEnd++;
            var token = data.AsSpan(position, tokenEnd - position);

            if (token.StartsWith("xref"u8) && (token.Length == 4 || Lexer.IsWhiteSpace(token[4])))
            {
                position += SkipUntil(position, "trailer"u8);
                trailers.Add(position);
                position += SkipUntil(position, "startxref"u8);
            }
            else if (TryParseObjHeader(token, out int num, out int gen))
            {
                int startPos = position + token.Length;
                if (num < _entries.Length && _entries[num].Type == 1 && _entries[num].Gen != gen)
                {
                    // keep the earlier definition with a different generation (as pdf.js)
                }
                else
                {
                    SetEntry(num, new Entry { Offset = position - _start, Gen = gen, Type = 1 }, overwrite: true);
                }
                var (matchPos, matchLen, isEndObj) = FindObjectEnd(startPos);
                int contentEnd = matchPos < 0 ? length : isEndObj ? matchPos + matchLen : matchPos;
                var content = data.AsSpan(position, Math.Max(0, contentEnd - position));
                int xrefTag = content.IndexOf("/XRef"u8);
                if (xrefTag >= 0 && xrefTag + 5 < content.Length && content[xrefTag + 5] < 64)
                {
                    xrefStms.Add(position - _start);
                    _xrefStms.Add(position - _start);
                }
                position = Math.Max(contentEnd, position + 1);
            }
            else if (token.StartsWith("trailer"u8) && (token.Length == 7 || Lexer.IsWhiteSpace(token[7])))
            {
                trailers.Add(position);
                int next = data.AsSpan(position + 7).IndexOf("startxref"u8);
                position = next < 0 ? length : position + 7 + next;
            }
            else
            {
                position += token.Length + 1;
            }
        }

        foreach (var stm in xrefStms) ReadXRef(stm, recoveryMode: true);

        var trailerDicts = new List<PdfDictionary>();
        bool isEncrypted = false;
        foreach (var trailerPos in trailers)
        {
            try
            {
                var parser = new Parser(new Lexer(data, trailerPos), this, allowStreams: true, recoveryMode: true);
                if (!ReferenceEquals(parser.GetObject(), PdfKeyword.Trailer)) continue;
                if (parser.GetObject() is not PdfDictionary dict) continue;
                trailerDicts.Add(dict);
                if (dict.ContainsKey(PdfName.Encrypt)) isEncrypted = true;
            }
            catch (Exception ex) when (ex is not PdfPasswordException && ex is not OperationCanceledException)
            {
            }
        }

        PdfDictionary? fallback = null;
        foreach (var dict in trailerDicts)
        {
            bool validPages;
            try
            {
                dict.Resolver = this;
                validPages = dict.Get(PdfName.Root) is PdfDictionary root && root.Get(PdfName.Pages) is PdfDictionary pages && pages.Get(PdfName.Count) is PdfNumber;
            }
            catch (Exception ex) when (ex is not PdfPasswordException && ex is not OperationCanceledException)
            {
                continue;
            }
            if (!validPages) continue;
            if ((!isEncrypted || dict.ContainsKey(PdfName.Encrypt)) && dict.ContainsKey(PdfName.ID)) return dict;
            fallback = dict;
        }
        if (fallback is not null) return fallback;
        if (_topDict is not null) return _topDict;

        // Last resort: find a catalog object and synthesize a trailer.
        for (int i = 0; i < _entries.Length; i++)
        {
            if (_entries[i].Type is not (1 or 2)) continue;
            PdfObject? obj;
            try
            {
                obj = Fetch(i, _entries[i].Gen);
            }
            catch (Exception ex) when (ex is not PdfPasswordException && ex is not OperationCanceledException)
            {
                continue;
            }
            var d = obj.AsDictionary();
            if (d is null) continue;
            if (d.ContainsKey(PdfName.Root)) return d;
            if (d.GetName(PdfName.Type)?.Value == "Catalog")
            {
                var trailer = new PdfDictionary(this);
                trailer.Set(PdfName.Root, new PdfReference(i, _entries[i].Gen));
                return trailer;
            }
        }
        throw new PdfFormatException("Invalid PDF structure");
    }

    private int SkipUntil(int offset, ReadOnlySpan<byte> what)
    {
        int idx = _data.AsSpan(offset).IndexOf(what);
        return idx < 0 ? _data.Length - offset : idx;
    }

    private static bool IsWordChar(byte b) => b is >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or (byte)'_';

    private static bool TryParseObjHeader(ReadOnlySpan<byte> token, out int num, out int gen)
    {
        num = gen = 0;
        int i = 0;
        if (!ReadInt(token, ref i, out num)) return false;
        if (i >= token.Length || !Lexer.IsWhiteSpace(token[i])) return false;
        while (i < token.Length && Lexer.IsWhiteSpace(token[i])) i++;
        if (!ReadInt(token, ref i, out gen)) return false;
        if (i >= token.Length || !Lexer.IsWhiteSpace(token[i])) return false;
        while (i < token.Length && Lexer.IsWhiteSpace(token[i])) i++;
        if (!token[i..].StartsWith("obj"u8)) return false;
        return i + 3 >= token.Length || !IsWordChar(token[i + 3]);
    }

    private static bool ReadInt(ReadOnlySpan<byte> s, ref int i, out int value)
    {
        value = 0;
        int startI = i;
        while (i < s.Length && s[i] >= '0' && s[i] <= '9')
        {
            if (value > 100_000_000) return false;
            value = value * 10 + (s[i++] - '0');
        }
        return i > startI;
    }

    /// <summary>Finds the end of an object: "endobj", or the start of the next "N G obj", "xref" or "trailer &lt;&lt;".</summary>
    private (int Pos, int Len, bool IsEndObj) FindObjectEnd(int start)
    {
        var data = _data;
        int length = data.Length;
        for (int i = start; i < length; i++)
        {
            byte b = data[i];
            bool boundaryBefore = i == 0 || !IsWordChar(data[i - 1]);
            if (!boundaryBefore) continue;
            if (b == 'e' && Matches(i, "endobj"u8) && (i + 6 >= length || !IsWordChar(data[i + 6])))
                return (i, 6, true);
            if (b == 'x' && Matches(i, "xref"u8) && (i + 4 >= length || !IsWordChar(data[i + 4])))
                return (i, 4, false);
            if (b == 't' && Matches(i, "trailer"u8))
            {
                int j = i + 7;
                while (j < length && Lexer.IsWhiteSpace(data[j])) j++;
                if (j + 1 < length && data[j] == '<' && data[j + 1] == '<') return (i, 7, false);
            }
            if (b >= '0' && b <= '9')
            {
                int j = i;
                if (TryParseObjHeaderAt(ref j)) return (i, j - i, false);
            }
        }
        return (-1, 0, false);
    }

    private bool TryParseObjHeaderAt(ref int j)
    {
        var data = _data;
        int length = data.Length;
        int p = j;
        while (p < length && data[p] >= '0' && data[p] <= '9') p++;
        if (p >= length || !Lexer.IsWhiteSpace(data[p])) return false;
        while (p < length && Lexer.IsWhiteSpace(data[p])) p++;
        int q = p;
        while (p < length && data[p] >= '0' && data[p] <= '9') p++;
        if (p == q || p >= length || !Lexer.IsWhiteSpace(data[p])) return false;
        while (p < length && Lexer.IsWhiteSpace(data[p])) p++;
        if (!Matches(p, "obj"u8) || (p + 3 < length && IsWordChar(data[p + 3]))) return false;
        j = p + 3;
        return true;
    }

    private bool Matches(int pos, ReadOnlySpan<byte> what) => pos + what.Length <= _data.Length && _data.AsSpan(pos, what.Length).SequenceEqual(what);
}
