using PdfViewer.Core.Graphics;
using PdfViewer.Core.Objects;

namespace PdfViewer.Core;

/// <summary>A page of a <see cref="PdfDocument"/>.</summary>
public sealed class PdfPage
{
    private static readonly PdfRect _letterSize = new(0, 0, 612, 792);
    
    private readonly PdfDocument.PageEntry _entry;
    private readonly Lazy<IReadOnlyList<PdfAnnotation>> _annotations;
    private readonly Lazy<IReadOnlyList<PdfLink>> _links;

    internal PdfPage(PdfDocument document, int index, PdfDocument.PageEntry entry)
    {
        Document = document;
        Index = index;
        _entry = entry;
        Dictionary = entry.Dict;

        var media = Sanitize(PdfRect.FromArray(entry.MediaBox)) ?? _letterSize;
        MediaBox = media;
        var crop = Sanitize(PdfRect.FromArray(entry.CropBox));
        var view = crop is { } c ? c.Intersect(media) : media;
        CropBox = view.IsEmpty ? media : view;

        var rotate = entry.Rotate % 360;
        if (rotate < 0) rotate += 360;
        Rotation = rotate % 90 == 0 ? rotate : 0;
        UserUnit = Dictionary.Get(PdfName.UserUnit) is PdfNumber { Value: > 0 } uu ? uu.Value : 1.0;

        _annotations = new Lazy<IReadOnlyList<PdfAnnotation>>(LoadAnnotations, LazyThreadSafetyMode.ExecutionAndPublication);
        _links = new Lazy<IReadOnlyList<PdfLink>>(LoadLinks, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public PdfDocument Document { get; }

    /// <summary>Zero-based page index.</summary>
    public int Index { get; }

    public PdfDictionary Dictionary { get; }
    public PdfRect MediaBox { get; }

    /// <summary>The visible region of the page (crop box clipped to the media box).</summary>
    public PdfRect CropBox { get; }

    /// <summary>Page rotation in degrees (0, 90, 180 or 270), clockwise.</summary>
    public int Rotation { get; }

    public double UserUnit { get; }

    /// <summary>Displayed width in points (1/72 inch), taking /Rotate and /UserUnit into account.</summary>
    public double Width => (Rotation % 180 == 0 ? CropBox.Width : CropBox.Height) * UserUnit;

    /// <summary>Displayed height in points, taking /Rotate and /UserUnit into account.</summary>
    public double Height => (Rotation % 180 == 0 ? CropBox.Height : CropBox.Width) * UserUnit;

    public string? Label => Document.GetPageLabel(Index);

    internal PdfDictionary? Resources => _entry.Resources;

    public IReadOnlyList<PdfAnnotation> Annotations => _annotations.Value;
    public IReadOnlyList<PdfLink> Links => _links.Value;

    /// <summary>
    /// Matrix mapping PDF user space of this page to a top-left based display space where the page occupies
    /// [0, Width*scale] x [0, Height*scale] with the given additional clockwise rotation (multiple of 90).
    /// </summary>
    public Matrix GetDisplayMatrix(double scale, int extraRotation = 0)
    {
        var rotation = ((Rotation + extraRotation) % 360 + 360) % 360;
        var box = CropBox;
        var s = scale * UserUnit;
        // Move the crop box origin to (0,0) and flip y so that y grows downwards.
        var m = new Matrix(1, 0, 0, -1, -box.Left, box.Top);
        double w = box.Width, h = box.Height;
        m = rotation switch
        {
            90 => m * new Matrix(0, 1, -1, 0, h, 0),
            180 => m * new Matrix(-1, 0, 0, -1, w, h),
            270 => m * new Matrix(0, -1, 1, 0, 0, w),
            _ => m,
        };
        return m * Matrix.Scaling(s, s);
    }

    /// <summary>Concatenated, decoded content stream bytes.</summary>
    public byte[] GetContentData()
    {
        switch (Dictionary.Get(PdfName.Contents))
        {
            case PdfStream stream:
                return SafeData(stream);
            case PdfArray array:
                using (var ms = new MemoryStream())
                {
                    foreach (var @object in array)
                    {
                        if (@object is not PdfStream s) continue;
                        ms.Write(SafeData(s));
                        ms.WriteByte((byte)'\n');
                    }

                    return ms.ToArray();
                }
            default:
                return [];
        }
    }

    private static byte[] SafeData(PdfStream stream)
    {
        try
        {
            return stream.GetData();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static PdfRect? Sanitize(PdfRect? r) => r is { } v && v.Width > 0 && v.Height > 0 && double.IsFinite(v.Width) && double.IsFinite(v.Height) ? v : null;

    private List<PdfAnnotation> LoadAnnotations()
    {
        var list = new List<PdfAnnotation>();
        if (Dictionary.Get(PdfName.Annots) is not PdfArray annots) return list;
        foreach (var t in annots)
        {
            if (t is PdfDictionary d && PdfAnnotation.TryCreate(this, d) is { } a) list.Add(a);
        }
        return list;
    }

    private IReadOnlyList<PdfLink> LoadLinks()
    {
        return (from annot 
            in Annotations 
            where annot.Subtype == "Link" 
            select PdfLink.FromAnnotation(Document, annot)).OfType<PdfLink>().ToList();
    }
}
