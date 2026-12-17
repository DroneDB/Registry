using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Registry.Web.Test.Support;

/// <summary>
/// The files of a small point shapefile, as the ESRI Shapefile Technical Description lays them out: the .shp with its
/// points, the .shx that indexes them and a .dbf with one numeric field ID. For a test that needs coordinates the test
/// data does not have (a shapefile in a projected CRS small enough to build at once).
/// </summary>
public static class ShapefileWriter
{
    private const int FileCode = 9994;
    private const int Version = 1000;
    private const int PointType = 1;
    private const int HeaderBytes = 100;

    // A point record: its header (number, content length) and its content (shape type, x, y)
    private const int PointContentBytes = 4 + 8 + 8;
    private const int PointRecordBytes = 8 + PointContentBytes;

    /// <summary>The .shp of <paramref name="points"/>, one record each, in order.</summary>
    public static byte[] PointShp(IReadOnlyList<(double X, double Y)> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var bytes = new byte[HeaderBytes + PointRecordBytes * points.Count];
        WriteHeader(bytes, points);
        for (var i = 0; i < points.Count; i++)
        {
            var record = bytes.AsSpan(HeaderBytes + PointRecordBytes * i);
            BinaryPrimitives.WriteInt32BigEndian(record, i + 1);
            BinaryPrimitives.WriteInt32BigEndian(record[4..], PointContentBytes / 2);
            BinaryPrimitives.WriteInt32LittleEndian(record[8..], PointType);
            BinaryPrimitives.WriteDoubleLittleEndian(record[12..], points[i].X);
            BinaryPrimitives.WriteDoubleLittleEndian(record[20..], points[i].Y);
        }

        return bytes;
    }

    /// <summary>The .shx of the .shp of <paramref name="points"/> (<see cref="PointShp"/>).</summary>
    public static byte[] PointShx(IReadOnlyList<(double X, double Y)> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var bytes = new byte[HeaderBytes + 8 * points.Count];
        WriteHeader(bytes, points);
        for (var i = 0; i < points.Count; i++)
        {
            var record = bytes.AsSpan(HeaderBytes + 8 * i);
            BinaryPrimitives.WriteInt32BigEndian(record, (HeaderBytes + PointRecordBytes * i) / 2);
            BinaryPrimitives.WriteInt32BigEndian(record[4..], PointContentBytes / 2);
        }

        return bytes;
    }

    /// <summary>A dBase III .dbf of <paramref name="count"/> records with the numeric field ID (1, 2, ...).</summary>
    public static byte[] IdDbf(int count)
    {
        const int fieldLength = 5;
        const int headerLength = 32 + 32 + 1;
        const int recordLength = 1 + fieldLength;

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write((byte)0x03);
            writer.Write([(byte)124, (byte)1, (byte)1]);
            writer.Write(count);
            writer.Write((short)headerLength);
            writer.Write((short)recordLength);
            writer.Write(new byte[20]);

            var name = new byte[11];
            Encoding.ASCII.GetBytes("ID").CopyTo(name, 0);
            writer.Write(name);
            writer.Write((byte)'N');
            writer.Write(new byte[4]);
            writer.Write((byte)fieldLength);
            writer.Write((byte)0);
            writer.Write(new byte[14]);
            writer.Write((byte)0x0D);

            for (var i = 1; i <= count; i++)
            {
                writer.Write((byte)' ');
                writer.Write(Encoding.ASCII.GetBytes(i.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    .PadLeft(fieldLength)));
            }

            writer.Write((byte)0x1A);
        }

        return stream.ToArray();
    }

    // The 100-byte header of a .shp or a .shx of `points` (the bounding box), whose length is that of `bytes`
    private static void WriteHeader(Span<byte> bytes, IReadOnlyList<(double X, double Y)> points)
    {
        BinaryPrimitives.WriteInt32BigEndian(bytes, FileCode);
        BinaryPrimitives.WriteInt32BigEndian(bytes[24..], bytes.Length / 2);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[28..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[32..], PointType);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[36..], points.Min(p => p.X));
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[44..], points.Min(p => p.Y));
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[52..], points.Max(p => p.X));
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[60..], points.Max(p => p.Y));
    }
}
