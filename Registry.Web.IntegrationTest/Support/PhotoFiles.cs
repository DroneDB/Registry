using System;
using System.Text;
using SkiaSharp;

namespace Registry.Web.Test.Support;

/// <summary>
/// Small JPEG files built in code, so that a test can index a photo whose XMP packet is damaged, or whose metadata
/// cannot be read, without a file of a customer.
/// </summary>
public static class PhotoFiles
{
    private const string DroneDeclarations =
        " xmlns:drone-dji=\"http://www.dji.com/drone-dji/1.0/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\"";

    private const string DroneAttributes =
        " drone-dji:GimbalPitchDegree=\"-90.00\" drone-dji:GimbalYawDegree=\"+117.30\"" +
        " drone-dji:GimbalRollDegree=\"+0.00\" drone-dji:RelativeAltitude=\"+100.00\"";

    private static readonly byte[] XmpId = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");

    /// <summary>A JPEG of 32 x 24 pixels with no metadata.</summary>
    public static byte[] Intact()
    {
        using var bitmap = new SKBitmap(32, 24);
        bitmap.Erase(SKColors.SteelBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    /// <summary>The photo with an XMP packet that is well formed.</summary>
    public static byte[] WithPacket(byte[] jpeg) => WithPacket(jpeg, Packet(closingTag: "xmp:Nickname"));

    /// <summary>The photo with an XMP packet whose closing tag is misspelled: the XML is not well formed.</summary>
    public static byte[] WithDamagedPacket(byte[] jpeg) => WithPacket(jpeg, Packet(closingTag: "xmp:Nick"));

    /// <summary>The photo cut after its first bytes: its metadata cannot be read.</summary>
    public static byte[] Truncated(byte[] jpeg) => jpeg[..30];

    private static string Packet(string closingTag) =>
        "<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n" +
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n" +
        $"<rdf:Description rdf:about=\"\"{DroneDeclarations}{DroneAttributes}>\n" +
        $"<xmp:Nickname>Quarry</{closingTag}>\n" +
        "</rdf:Description>\n</rdf:RDF>\n</x:xmpmeta>\n<?xpacket end=\"w\"?>";

    /// <summary>The packet in an APP1 segment right after the start of image.</summary>
    private static byte[] WithPacket(byte[] jpeg, string packet)
    {
        var body = Encoding.UTF8.GetBytes(packet);
        var length = XmpId.Length + body.Length + 2;
        var segment = new byte[2 + length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        segment[2] = (byte)(length >> 8);
        segment[3] = (byte)length;
        XmpId.CopyTo(segment, 4);
        body.CopyTo(segment, 4 + XmpId.Length);

        var result = new byte[jpeg.Length + segment.Length];
        jpeg.AsSpan(0, 2).CopyTo(result);
        segment.CopyTo(result, 2);
        jpeg.AsSpan(2).CopyTo(result.AsSpan(2 + segment.Length));
        return result;
    }
}
