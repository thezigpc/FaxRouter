/// <summary>Minimal TIFF-F style writer/reader: uncompressed, 1 bit, WhiteIsZero, one strip per page.</summary>
static class TiffF
{
    public const int Width = 1728, Rows = 1100, Stride = Width / 8;

    public static List<byte[]> WriteTestDocument(string path, int pages)
    {
        var images = new List<byte[]>();
        var rng = new Random(38);
        for (int p = 0; p < pages; p++)
        {
            var img = new byte[Stride * Rows];
            for (int y = 0; y < Rows; y++)
                for (int x = 0; x < Stride; x++)
                {
                    // Page-specific bands plus a few random specks so pages differ and compress non-trivially.
                    bool band = ((y / (20 + 10 * p)) % 2 == 0) && (x % (8 + p) < 3);
                    img[y * Stride + x] = band ? (byte)0xFF : (rng.Next(200) == 0 ? (byte)0x18 : (byte)0);
                }
            images.Add(img);
        }
        using var w = new BinaryWriter(File.Create(path));
        w.Write((ushort)0x4949); w.Write((ushort)42); w.Write(8u);
        const int Entries = 15;
        for (int p = 0; p < pages; p++)
        {
            long ifd = w.BaseStream.Position;
            long after = ifd + 2 + Entries * 12 + 4;
            long xres = after, yres = after + 8, data = after + 16;
            long next = p == pages - 1 ? 0 : data + images[p].Length;
            w.Write((ushort)Entries);
            void Tag(ushort tag, ushort type, uint count, uint value) { w.Write(tag); w.Write(type); w.Write(count); w.Write(value); }
            Tag(254, 4, 1, 2);                         // NewSubfileType: page
            Tag(256, 4, 1, Width);
            Tag(257, 4, 1, Rows);
            Tag(258, 3, 1, 1);                         // BitsPerSample
            Tag(259, 3, 1, 1);                         // Compression: none
            Tag(262, 3, 1, 0);                         // Photometric: WhiteIsZero
            Tag(266, 3, 1, 1);                         // FillOrder: MSB first
            Tag(273, 4, 1, (uint)data);                // StripOffsets
            Tag(277, 3, 1, 1);                         // SamplesPerPixel
            Tag(278, 4, 1, Rows);                      // RowsPerStrip
            Tag(279, 4, 1, (uint)images[p].Length);    // StripByteCounts
            Tag(282, 5, 1, (uint)xres);
            Tag(283, 5, 1, (uint)yres);
            Tag(296, 3, 1, 2);                         // ResolutionUnit: inch
            Tag(297, 3, 2, (uint)(p | (pages << 16))); // PageNumber
            w.Write((uint)next);
            w.Write(204u); w.Write(1u); w.Write(98u); w.Write(1u);
            w.Write(images[p]);
        }
        return images;
    }

    /// <summary>Decode a received (G3/G4) TIFF to raw pages with libtiff's tiffcp (path in env TIFFCP); null if unavailable.</summary>
    public static List<byte[]>? DecodeReceived(string rxFile)
    {
        var tiffcp = Environment.GetEnvironmentVariable("TIFFCP");
        if (tiffcp is null || !File.Exists(tiffcp) || !File.Exists(rxFile)) return null;
        var raw = rxFile + ".raw.tif";
        using (var pr = System.Diagnostics.Process.Start(tiffcp, ["-c", "none", "-f", "msb2lsb", rxFile, raw])!) pr.WaitForExit();
        return File.Exists(raw) ? ReadUncompressedPages(raw) : null;
    }

    /// <summary>Reads every page of an uncompressed 1-bit little-endian TIFF into packed rows (WhiteIsZero).</summary>
    public static List<byte[]> ReadUncompressedPages(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b[0] != 'I') throw new NotSupportedException("expects little-endian TIFF");
        uint U32(long o) => BitConverter.ToUInt32(b, (int)o);
        ushort U16(long o) => BitConverter.ToUInt16(b, (int)o);
        var pages = new List<byte[]>();
        for (uint ifd = U32(4); ifd != 0;)
        {
            int n = U16(ifd); uint width = 0, rows = 0, photometric = 0; var offsets = new List<uint>(); var counts = new List<uint>();
            for (int i = 0; i < n; i++)
            {
                long e = ifd + 2 + i * 12; ushort tag = U16(e), type = U16(e + 2); uint count = U32(e + 4);
                uint Val(int k) { long vo = (type == 3 ? 2 : 4) * count <= 4 ? e + 8 : U32(e + 8); return type == 3 ? U16(vo + 2 * k) : U32(vo + 4 * k); }
                switch (tag)
                {
                    case 256: width = Val(0); break;
                    case 257: rows = Val(0); break;
                    case 262: photometric = Val(0); break;
                    case 273: for (int k = 0; k < count; k++) offsets.Add(Val(k)); break;
                    case 279: for (int k = 0; k < count; k++) counts.Add(Val(k)); break;
                }
            }
            var img = new byte[(width / 8) * rows]; int pos = 0;
            for (int s = 0; s < offsets.Count; s++) { Array.Copy(b, offsets[s], img, pos, Math.Min(counts[s], img.Length - pos)); pos += (int)counts[s]; }
            if (photometric == 1) for (int i = 0; i < img.Length; i++) img[i] = (byte)~img[i]; // normalise BlackIsZero
            pages.Add(img);
            ifd = U32(ifd + 2 + n * 12);
        }
        return pages;
    }
}
