using PdfViewer.Core.Objects;

namespace PdfViewer.Core.Filters;

/// <summary>Applies the /Filter chain of a stream (ISO 32000-1, 7.4).</summary>
public static class StreamDecoder
{
    /// <summary>Upper bound for decoded stream sizes to protect against decompression bombs.</summary>
    public static long MaxDecodedSize { get; set; } = 512L * 1024 * 1024;

    public static byte[] Decode(PdfStream stream) => Decode(stream, stopAtImageFilter: false, out _, out _);

    /// <summary>
    /// Decodes all filters. With <paramref name="stopAtImageFilter"/> the chain stops before an image codec
    /// (DCT/JPX/JBIG2) so the image decoder can handle it with full knowledge of the image dictionary.
    /// </summary>
    internal static byte[] Decode(PdfStream stream, bool stopAtImageFilter, out string? imageFilter, out PdfDictionary? imageParms)
    {
        imageFilter = null;
        imageParms = null;
        var data = stream.GetEncodedData();
        foreach (var (name, parms) in GetFilters(stream.Dictionary))
        {
            if (data.Length == 0) return data;
            if (stopAtImageFilter && IsImageCodec(name))
            {
                imageFilter = NormalizeName(name);
                imageParms = parms;
                return data;
            }
            data = Apply(data, name, parms, stream.Dictionary);
            if (data.LongLength > MaxDecodedSize) throw new InvalidDataException("Decoded stream too large");
        }
        return data;
    }

    internal static List<(string Name, PdfDictionary? Parms)> GetFilters(PdfDictionary dict)
    {
        var result = new List<(string, PdfDictionary?)>();
        var filter = dict.Get(PdfName.Filter, PdfName.F);
        var parms = dict.Get(PdfName.DecodeParms, PdfName.DP);
        switch (filter)
        {
            case PdfName name:
                result.Add((name.Value, parms as PdfDictionary ?? (parms as PdfArray is { Count: > 0 } pa ? pa[0] as PdfDictionary : null)));
                break;
            case PdfArray array:
                var parmsArray = parms as PdfArray;
                for (int i = 0; i < array.Count; i++)
                {
                    if (array[i] is not PdfName n) continue;
                    PdfDictionary? p = parmsArray is not null && i < parmsArray.Count ? parmsArray[i] as PdfDictionary : (i == 0 ? parms as PdfDictionary : null);
                    result.Add((n.Value, p));
                }
                break;
        }
        return result;
    }

    internal static bool IsImageCodec(string name) => name is "DCTDecode" or "DCT" or "JPXDecode" or "JPX" or "JBIG2Decode";

    internal static string NormalizeName(string name) => name switch
    {
        "Fl" => "FlateDecode",
        "LZW" => "LZWDecode",
        "A85" => "ASCII85Decode",
        "AHx" => "ASCIIHexDecode",
        "RL" => "RunLengthDecode",
        "CCF" => "CCITTFaxDecode",
        "DCT" => "DCTDecode",
        "JPX" => "JPXDecode",
        _ => name,
    };

    /// <summary>Decodes JBIG2 data to rows of 1-bit samples (0 = black) of the given size.</summary>
    internal static byte[] DecodeJbig2(byte[] data, PdfDictionary? parms, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new Jbig2Exception("Missing image size");
        return Jbig2Decoder.Decode(data, (parms?.Get(PdfName.JBIG2Globals) as PdfStream)?.GetData(), width, height);
    }

    internal static byte[] Apply(byte[] data, string name, PdfDictionary? parms, PdfDictionary streamDict)
    {
        switch (NormalizeName(name))
        {
            case "FlateDecode":
                return PredictorFilter.Apply(FlateFilter.Decode(data), parms);
            case "LZWDecode":
                return PredictorFilter.Apply(LzwFilter.Decode(data, parms?.GetInt(PdfName.EarlyChange, 1) ?? 1), parms);
            case "ASCII85Decode":
                return Ascii85Filter.Decode(data);
            case "ASCIIHexDecode":
                return AsciiHexFilter.Decode(data);
            case "RunLengthDecode":
                return RunLengthFilter.Decode(data);
            case "CCITTFaxDecode":
                return CcittFaxDecoder.Decode(data, parms, streamDict);
            case "DCTDecode":
                return JpegDecoder.DecodeComponents(data, parms, streamDict, out _, out _, out _);
            case "JPXDecode":
                var image = Jpeg2000Decoder.Decode(data);
                return image.GetSamples8(image.Colors.Length);
            case "JBIG2Decode":
                return DecodeJbig2(data, parms, streamDict.Get(PdfName.Width, PdfName.W).AsInt(), streamDict.Get(PdfName.Height, PdfName.H).AsInt());
            case "Crypt":
                return data;
            default:
                throw new NotSupportedException($"Filter {name} is not supported");
        }
    }
}
