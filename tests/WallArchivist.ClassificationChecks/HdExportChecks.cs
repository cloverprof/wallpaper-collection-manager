using System.Buffers.Binary;
using System.IO;
using System.Text;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class HdExportChecks
{
    public static void Run(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-hdexport-");
        try
        {
            RunPkgArchiveChecks(tempDir.FullName, check);
            RunTexDecoderChecks(tempDir.FullName, check);
            RunResolutionAndTimestampChecks(check);
            RunWicRoundTripAndWebChecks(tempDir.FullName, check);
            RunSceneHwndSafetyChecks(check);
            Console.WriteLine("HD export & PKG/TEX unpacker checks passed.");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void RunPkgArchiveChecks(string root, Action<bool, string> check)
    {
        // 1. Synthetic PKGV0001 and PKGV0002 archives with TEX, image, audio, and duplicate filenames across folders.
        byte[] texRgba = BuildSyntheticTex(
            texbVersion: 3,
            format: TexPixelFormat.Rgba8888,
            texW: 4, texH: 4, imgW: 4, imgH: 4,
            payload: BuildSolidRgba(4, 4, r: 220, g: 40, b: 80, a: 255));
        byte[] fakeMp3 = Encoding.ASCII.GetBytes("ID3\x03\x00fake-audio-payload");
        byte[] fakeJson = Encoding.UTF8.GetBytes("""{"scene":"demo"}""");

        string pkgV1 = Path.Combine(root, "scene_v1.pkg");
        WriteSyntheticPkg(pkgV1, "PKGV0001", [
            ("materials/bg.tex", texRgba),
            ("effects/bg.tex", texRgba),
            ("sounds/bgm.mp3", fakeMp3),
            ("scene.json", fakeJson)
        ]);

        var infoV1 = PkgTexUnpacker.InspectPackage(pkgV1);
        check(infoV1.VersionMagic == "PKGV0001" && infoV1.Entries.Count == 4,
            "PKGV0001 header and entry count parsed cleanly");
        check(infoV1.Entries[0].Category == PkgEntryCategory.Texture
            && infoV1.Entries[0].Width == 4 && infoV1.Entries[0].Height == 4
            && infoV1.Entries[2].Category == PkgEntryCategory.Audio
            && infoV1.Entries[3].Category == PkgEntryCategory.Other,
            "PKG entries classify into Texture/Audio/Other and peek TEX dimensions lazily");
        check(PkgTexUnpacker.ReadEntryBytes(pkgV1, infoV1.Entries[2]).SequenceEqual(fakeMp3),
            "PKG on-demand entry byte slicing returns exact payload");

        var preview = PkgTexUnpacker.DecodeEntryPreviewBgra(pkgV1, infoV1.Entries[0], maxEdge: 64);
        check(preview is { Width: 4, Height: 4 }
            && preview.Pixels[0] == 80 && preview.Pixels[1] == 40 && preview.Pixels[2] == 220 && preview.Pixels[3] == 255,
            "DecodeEntryPreviewBgra decodes TEX entry into accurate BGRA8888");
        check(PkgTexUnpacker.DecodeEntryPreviewBgra(pkgV1, infoV1.Entries[2]) is null,
            "DecodeEntryPreviewBgra returns null for non-visual audio entries");

        // Selective extraction with duplicate basenames + TEX->PNG conversion + progress callback
        string extractDir = Path.Combine(root, "extracted");
        int progressCalls = 0;
        var extractResult = PkgTexUnpacker.ExtractEntriesAsync(
            pkgV1,
            [infoV1.Entries[0], infoV1.Entries[1], infoV1.Entries[2]],
            extractDir,
            convertTexToPng: true,
            progress: new Progress<PkgExtractProgress>(_ => Interlocked.Increment(ref progressCalls))).GetAwaiter().GetResult();

        check(extractResult.ExtractedCount == 3 && extractResult.FailedCount == 0 && extractResult.OutputFiles.Count == 3,
            "ExtractEntriesAsync extracts all selected entries cleanly");
        check(extractResult.OutputFiles.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3
            && File.Exists(Path.Combine(extractDir, "bg.png"))
            && File.Exists(Path.Combine(extractDir, "bg_2.png"))
            && File.Exists(Path.Combine(extractDir, "bgm.mp3")),
            "ExtractEntriesAsync generates unique collision-free filenames and converts TEX to PNG");
        byte[] exportedPngHeader = File.ReadAllBytes(Path.Combine(extractDir, "bg.png"));
        check(exportedPngHeader.Length > 8 && exportedPngHeader[0] == 0x89 && exportedPngHeader[1] == 0x50,
            "Extracted TEX-converted PNG has valid PNG signature");

        // PKGV0002 archive check
        string pkgV2 = Path.Combine(root, "scene_v2.mpkg");
        WriteSyntheticPkg(pkgV2, "PKGV0002", [("materials/layer.tex", texRgba)]);
        var infoV2 = PkgTexUnpacker.InspectPackage(pkgV2);
        check(infoV2.VersionMagic == "PKGV0002" && infoV2.Entries.Count == 1,
            "PKGV0002 .mpkg archive parsed cleanly");

        // Security: corrupt header magic rejected
        string badMagicPkg = Path.Combine(root, "bad_magic.pkg");
        WriteSyntheticPkg(badMagicPkg, "EVIL0001", [("a.txt", [1, 2, 3])]);
        check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackage(badMagicPkg)),
            "Corrupt PKG header magic is rejected");

        // Security: path-traversal entry (../) rejected
        string traversalPkg = Path.Combine(root, "traversal.pkg");
        WriteSyntheticPkg(traversalPkg, "PKGV0001", [("materials/../../escape.png", [1, 2, 3])]);
        check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackage(traversalPkg)),
            "Path-traversal PKG entry (../) is rejected");

        // Security: rooted entry path rejected
        string rootedPkg = Path.Combine(root, "rooted.pkg");
        WriteSyntheticPkg(rootedPkg, "PKGV0001", [(@"C:\Windows\win.ini", [1, 2, 3])]);
        check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackage(rootedPkg)),
            "Rooted PKG entry path is rejected");

        // Security: out-of-bounds entry slice rejected
        string oobPkg = Path.Combine(root, "oob.pkg");
        using (var fs = File.Create(oobPkg))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8))
        {
            bw.Write(8);
            bw.Write(Encoding.ASCII.GetBytes("PKGV0001"));
            bw.Write(1);
            byte[] p = Encoding.UTF8.GetBytes("ok.bin");
            bw.Write(p.Length);
            bw.Write(p);
            bw.Write(0);
            bw.Write(99999); // way beyond file length
        }
        check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackage(oobPkg)),
            "Out-of-bounds PKG entry length is rejected");
    }

    private static void RunTexDecoderChecks(string root, Action<bool, string> check)
    {
        // 1. RGBA8888 with power-of-two padding crop (8x8 texture, 5x3 logical image)
        byte[] paddedRgba = new byte[8 * 8 * 4];
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                int o = (y * 8 + x) * 4;
                paddedRgba[o] = (byte)(x * 30);     // R
                paddedRgba[o + 1] = (byte)(y * 40); // G
                paddedRgba[o + 2] = 177;            // B
                paddedRgba[o + 3] = 250;            // A
            }
        }
        byte[] texCrop = BuildSyntheticTex(1, TexPixelFormat.Rgba8888, texW: 8, texH: 8, imgW: 5, imgH: 3, paddedRgba);
        var decodedCrop = TexImageDecoder.Decode(texCrop);
        int checkPx = (2 * 5 + 4) * 4; // (x=4, y=2) in cropped 5x3 image
        check(decodedCrop.Width == 5 && decodedCrop.Height == 3
            && decodedCrop.BgraPixels is { Length: 5 * 3 * 4 }
            && decodedCrop.BgraPixels[checkPx] == 177       // B
            && decodedCrop.BgraPixels[checkPx + 1] == 80    // G = 2*40
            && decodedCrop.BgraPixels[checkPx + 2] == 120   // R = 4*30
            && decodedCrop.BgraPixels[checkPx + 3] == 250,  // A
            "TEX RGBA8888 (TEXB0001) decodes and accurately crops power-of-two padding (8x8 -> 5x3)");

        // 2. RG88 (Luminance + Alpha)
        byte[] rg88 = [100, 128, 200, 64, 50, 255, 255, 0]; // 2x2
        byte[] texRg88 = BuildSyntheticTex(2, TexPixelFormat.Rg88, 2, 2, 2, 2, rg88);
        var decRg88 = TexImageDecoder.Decode(texRg88);
        check(decRg88.BgraPixels is { Length: 16 }
            && decRg88.BgraPixels[0] == 100 && decRg88.BgraPixels[1] == 100 && decRg88.BgraPixels[2] == 100 && decRg88.BgraPixels[3] == 128
            && decRg88.BgraPixels[4] == 200 && decRg88.BgraPixels[7] == 64,
            "TEX RG88 decodes luminance and alpha channels cleanly");

        // 3. R8 (Grayscale opaque)
        byte[] r8 = [10, 90, 180, 240];
        byte[] texR8 = BuildSyntheticTex(3, TexPixelFormat.R8, 2, 2, 2, 2, r8);
        var decR8 = TexImageDecoder.Decode(texR8);
        check(decR8.BgraPixels is { Length: 16 }
            && decR8.BgraPixels[8] == 180 && decR8.BgraPixels[9] == 180 && decR8.BgraPixels[10] == 180 && decR8.BgraPixels[11] == 255,
            "TEX R8 decodes single-channel grayscale with opaque alpha");

        // 4. DXT1 (BC1) opaque 4-color mode (c0 > c1): pure red (0xF800) & pure blue (0x001F)
        byte[] dxt1Block = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(dxt1Block.AsSpan(0, 2), 0xF800); // c0 = Red (255,0,0)
        BinaryPrimitives.WriteUInt16LittleEndian(dxt1Block.AsSpan(2, 2), 0x001F); // c1 = Blue (0,0,255)
        // pixel0=0 (Red), pixel1=1 (Blue), pixel2=2 (2/3 Red + 1/3 Blue), pixel3=3 (1/3 Red + 2/3 Blue)
        BinaryPrimitives.WriteUInt32LittleEndian(dxt1Block.AsSpan(4, 4), 0b_11_10_01_00u);
        byte[] texDxt1 = BuildSyntheticTex(3, TexPixelFormat.Dxt1, 4, 4, 4, 4, dxt1Block);
        var decDxt1 = TexImageDecoder.Decode(texDxt1);
        check(decDxt1.BgraPixels is { Length: 64 }
            && decDxt1.BgraPixels[0] == 0 && decDxt1.BgraPixels[1] == 0 && decDxt1.BgraPixels[2] == 255 && decDxt1.BgraPixels[3] == 255
            && decDxt1.BgraPixels[4] == 255 && decDxt1.BgraPixels[5] == 0 && decDxt1.BgraPixels[6] == 0 && decDxt1.BgraPixels[7] == 255
            && decDxt1.BgraPixels[8] == 85 && decDxt1.BgraPixels[10] == 170,
            "TEX DXT1 (BC1) decodes RGB565 endpoints and 4-color interpolation accurately");

        // 5. DXT1 transparent mode (c0 <= c1)
        byte[] dxt1AlphaBlock = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(dxt1AlphaBlock.AsSpan(0, 2), 0x001F);
        BinaryPrimitives.WriteUInt16LittleEndian(dxt1AlphaBlock.AsSpan(2, 2), 0xF800);
        BinaryPrimitives.WriteUInt32LittleEndian(dxt1AlphaBlock.AsSpan(4, 4), 0b_11_10_01_00u); // pixel3 = transparent
        var decDxt1Alpha = TexImageDecoder.Decode(BuildSyntheticTex(3, TexPixelFormat.Dxt1, 4, 4, 4, 4, dxt1AlphaBlock));
        check(decDxt1Alpha.BgraPixels is { Length: 64 } && decDxt1Alpha.BgraPixels[15] == 0,
            "TEX DXT1 (BC1) 1-bit transparent mode produces alpha=0 for index 3");

        // 6. DXT3 (BC2) explicit 4-bit alpha
        byte[] dxt3Block = new byte[16];
        // pixel0 alpha=0xF (255), pixel1 alpha=0x8 (136), pixel2 alpha=0x0 (0)
        BinaryPrimitives.WriteUInt64LittleEndian(dxt3Block.AsSpan(0, 8), 0x0000_0000_0000_008Ful);
        BinaryPrimitives.WriteUInt16LittleEndian(dxt3Block.AsSpan(8, 2), 0x07E0); // pure Green
        BinaryPrimitives.WriteUInt16LittleEndian(dxt3Block.AsSpan(10, 2), 0x0000);
        BinaryPrimitives.WriteUInt32LittleEndian(dxt3Block.AsSpan(12, 4), 0u);
        var decDxt3 = TexImageDecoder.Decode(BuildSyntheticTex(3, TexPixelFormat.Dxt3, 4, 4, 4, 4, dxt3Block));
        check(decDxt3.BgraPixels is { Length: 64 }
            && decDxt3.BgraPixels[1] == 255 && decDxt3.BgraPixels[3] == 255
            && decDxt3.BgraPixels[7] == 0x88 && decDxt3.BgraPixels[11] == 0,
            "TEX DXT3 (BC2) decodes explicit 4-bit alpha and color blocks accurately");

        // 7. DXT5 (BC3) interpolated alpha
        byte[] dxt5Block = new byte[16];
        dxt5Block[0] = 210; // a0
        dxt5Block[1] = 70;  // a1 (a0 > a1 => 7-step interpolation; index 2 = (6*210+70+3)/7 = 190)
        // pixel0=0 (210), pixel1=1 (70), pixel2=2 (190) => bits: 000 | 001<<3 | 010<<6 = 0 + 8 + 128 = 136 (0x88)
        dxt5Block[2] = 0x88;
        BinaryPrimitives.WriteUInt16LittleEndian(dxt5Block.AsSpan(8, 2), 0xFFFF); // white
        BinaryPrimitives.WriteUInt16LittleEndian(dxt5Block.AsSpan(10, 2), 0x0000);
        BinaryPrimitives.WriteUInt32LittleEndian(dxt5Block.AsSpan(12, 4), 0u);
        var decDxt5 = TexImageDecoder.Decode(BuildSyntheticTex(3, TexPixelFormat.Dxt5, 4, 4, 4, 4, dxt5Block));
        check(decDxt5.BgraPixels is { Length: 64 }
            && decDxt5.BgraPixels[0] == 255 && decDxt5.BgraPixels[3] == 210
            && decDxt5.BgraPixels[7] == 70 && decDxt5.BgraPixels[11] == 190,
            "TEX DXT5 (BC3) decodes interpolated alpha endpoints accurately");

        // 8. LZ4-compressed TEX block (with overlapping RLE match: 4 literals + 60-byte repeat of those 4 bytes = 64 bytes)
        byte[] raw4x4 = BuildSolidRgba(4, 4, r: 33, g: 144, b: 222, a: 255);
        // LZ4 sequence: token = (4 << 4) | 15 = 0x4F, literals = [33,144,222,255], offset = 4 (0x04,0x00),
        // extra matchLen = 60 - 19 = 41 (0x29). Total output = 4 + (15 + 4 + 41) = 64 bytes!
        byte[] lz4Compressed = [0x4F, 33, 144, 222, 255, 0x04, 0x00, 41];
        byte[] texLz4 = BuildSyntheticTex(3, TexPixelFormat.Rgba8888, 4, 4, 4, 4, lz4Compressed, isLz4: true, uncompressedSize: raw4x4.Length);
        var decLz4 = TexImageDecoder.Decode(texLz4);
        check(decLz4.Metadata.IsLz4Compressed
            && decLz4.BgraPixels is { Length: 64 }
            && decLz4.BgraPixels[0] == 222 && decLz4.BgraPixels[1] == 144 && decLz4.BgraPixels[2] == 33 && decLz4.BgraPixels[3] == 255
            && decLz4.BgraPixels[60] == 222 && decLz4.BgraPixels[62] == 33,
            "TEX LZ4 block decompressor handles literals and overlapping RLE matches cleanly");

        // 9. Embedded PNG, JPEG, and MP4 container passthrough
        string samplePngPath = Path.Combine(root, "embed_src.png");
        WallpaperHdExporter.SaveBgraAsImageAsync(
            BuildSolidBgra(4, 4, b: 12, g: 240, r: 50, a: 255), 4, 4, 4, 4, ExportImageFormat.Png, samplePngPath).GetAwaiter().GetResult();
        byte[] realPngBytes = File.ReadAllBytes(samplePngPath);
        byte[] texPng = BuildSyntheticTex(3, TexPixelFormat.Rgba8888, 4, 4, 4, 4, realPngBytes, freeImageFormat: 13);
        var decPng = TexImageDecoder.Decode(texPng, decodeEmbeddedImageToBgra: true);
        check(decPng.Metadata.EmbeddedFormat == TexContainerFormat.Png
            && decPng.SuggestedExtension == ".png"
            && decPng.EmbeddedContainerBytes is not null && decPng.EmbeddedContainerBytes.SequenceEqual(realPngBytes)
            && decPng.BgraPixels is { Length: 64 } && decPng.BgraPixels[1] == 240,
            "TEX embedded PNG container passes through losslessly and decodes preview BGRA");

        byte[] fakeJpgBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01];
        byte[] texJpg = BuildSyntheticTex(3, TexPixelFormat.Rgba8888, 4, 4, 4, 4, fakeJpgBytes, freeImageFormat: -1);
        var decJpg = TexImageDecoder.Decode(texJpg);
        check(decJpg.Metadata.EmbeddedFormat == TexContainerFormat.Jpeg
            && decJpg.SuggestedExtension == ".jpg"
            && decJpg.EmbeddedContainerBytes!.SequenceEqual(fakeJpgBytes),
            "TEX embedded JPEG detected by magic bytes even when FreeImageFormat is -1");

        byte[] fakeMp4Bytes = [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0, 0, 0, 0];
        byte[] texMp4 = BuildSyntheticTex(4, TexPixelFormat.Rgba8888, 1920, 1080, 1920, 1080, fakeMp4Bytes, freeImageFormat: -1, isVideoMp4: true);
        var decMp4 = TexImageDecoder.Decode(texMp4);
        check(decMp4.Metadata.EmbeddedFormat == TexContainerFormat.Mp4
            && decMp4.Metadata.IsVideoTexture
            && decMp4.SuggestedExtension == ".mp4"
            && decMp4.EmbeddedContainerBytes!.SequenceEqual(fakeMp4Bytes),
            "TEXB0004 embedded MP4 video texture passes through natively without corruption");

        // 10. TEXB0004 extended mipmap header (conditionJson metadata)
        byte[] texV4Extended = BuildSyntheticTexV4Extended(2, 2, BuildSolidRgba(2, 2, r: 99, g: 150, b: 210, a: 255));
        var decV4Ext = TexImageDecoder.Decode(texV4Extended);
        check(decV4Ext.Metadata.ContainerVersion == 4
            && decV4Ext.Width == 2 && decV4Ext.Height == 2
            && decV4Ext.BgraPixels is { Length: 16 }
            && decV4Ext.BgraPixels[0] == 210 && decV4Ext.BgraPixels[1] == 150 && decV4Ext.BgraPixels[2] == 99,
            "TEXB0004 extended mipmap header with conditionJson decodes cleanly");

        // 11. Corrupt LZ4 0xFF length extension throws InvalidDataException (never OverflowException)
        byte[] badLz4Lit = new byte[1024];
        badLz4Lit[0] = 0xF0; // literalLen == 15
        Array.Fill(badLz4Lit, (byte)0xFF, 1, badLz4Lit.Length - 1);
        bool lz4LitSafe = false;
        try { TexImageDecoder.DecompressLz4Block(badLz4Lit, new byte[64]); }
        catch (InvalidDataException) { lz4LitSafe = true; }
        check(lz4LitSafe, "LZ4 decompressor throws InvalidDataException (never OverflowException) on 0xFF literal extension bomb");

        byte[] badLz4Match = new byte[1024];
        badLz4Match[0] = 0x1F; // 1 literal, matchLen == 15 + 4
        badLz4Match[1] = 0x42; // literal byte
        badLz4Match[2] = 0x01; // offset = 1
        badLz4Match[3] = 0x00;
        Array.Fill(badLz4Match, (byte)0xFF, 4, badLz4Match.Length - 4);
        bool lz4MatchSafe = false;
        try { TexImageDecoder.DecompressLz4Block(badLz4Match, new byte[64]); }
        catch (InvalidDataException) { lz4MatchSafe = true; }
        check(lz4MatchSafe, "LZ4 decompressor throws InvalidDataException (never OverflowException) on 0xFF match extension bomb");

        // 12. Windows reserved DOS device filenames are safely prefixed and extractable
        check(PkgTexUnpacker.SanitizeOutputBaseName("CON") == "_CON"
            && PkgTexUnpacker.SanitizeOutputBaseName("aux") == "_aux"
            && PkgTexUnpacker.SanitizeOutputBaseName("NUL") == "_NUL"
            && PkgTexUnpacker.SanitizeOutputBaseName("COM1") == "_COM1"
            && PkgTexUnpacker.SanitizeOutputBaseName("LPT9") == "_LPT9"
            && PkgTexUnpacker.SanitizeOutputBaseName("prn.backup") == "_prn.backup"
            && PkgTexUnpacker.SanitizeOutputBaseName("normal_tex") == "normal_tex",
            "PkgTexUnpacker.SanitizeOutputBaseName prefixes Windows reserved device names cleanly");

        string reservedPkgPath = Path.Combine(root, "reserved_names.pkg");
        byte[] tinyRgbaTex = BuildSyntheticTex(3, TexPixelFormat.Rgba8888, 2, 2, 2, 2, BuildSolidRgba(2, 2, 10, 20, 30, 255));
        WriteSyntheticPkg(reservedPkgPath, "PKGV0001",
        [
            ("materials/aux.tex", tinyRgbaTex),
            ("audio/nul.mp3", [0x49, 0x44, 0x33, 0x03]),
            ("video/movie.tex", texMp4)
        ]);
        var reservedPkg = PkgTexUnpacker.InspectPackage(reservedPkgPath);
        var videoEntry = reservedPkg.Entries.Single(e => e.FileName == "movie.tex");
        check(videoEntry.Category == PkgEntryCategory.Video
            && PkgTexUnpacker.DecodeEntryPreviewBgra(reservedPkgPath, videoEntry) is null,
            "DecodeEntryPreviewBgra skips video .tex entries immediately without allocating full payload");

        string reservedOutDir = Path.Combine(root, "reserved_out");
        var reservedExtract = PkgTexUnpacker.ExtractEntriesAsync(
            reservedPkgPath,
            reservedPkg.Entries.Where(e => e.FileName is "aux.tex" or "nul.mp3").ToList(),
            reservedOutDir,
            convertTexToPng: true).GetAwaiter().GetResult();
        check(reservedExtract.ExtractedCount == 2 && reservedExtract.FailedCount == 0
            && reservedExtract.OutputFiles.Any(p => Path.GetFileName(p).Equals("_aux.png", StringComparison.OrdinalIgnoreCase))
            && reservedExtract.OutputFiles.Any(p => Path.GetFileName(p).Equals("_nul.mp3", StringComparison.OrdinalIgnoreCase)),
            "PKG extraction safely extracts Windows reserved device names (_aux.png, _nul.mp3) without error");
    }

    private static void RunResolutionAndTimestampChecks(Action<bool, string> check)
    {
        check(WallpaperHdExporter.ComputeOutputDimensions(3840, 2160, ExportResolutionPreset.Original) == (3840, 2160),
            "Original preset preserves source dimensions");
        check(WallpaperHdExporter.ComputeOutputDimensions(3840, 2160, ExportResolutionPreset.Fhd1080p) == (1920, 1080),
            "1080p preset scales 4K 16:9 down to exact 1920x1080");
        check(WallpaperHdExporter.ComputeOutputDimensions(3440, 1440, ExportResolutionPreset.Fhd1080p) == (1920, 804),
            "21:9 ultrawide preserves aspect ratio inside 1080p bounding box (never stretches)");
        check(WallpaperHdExporter.ComputeOutputDimensions(1080, 1920, ExportResolutionPreset.Fhd1080p) == (608, 1080),
            "9:16 portrait preserves aspect ratio inside 1080p bounding box");
        check(WallpaperHdExporter.ComputeOutputDimensions(1280, 720, ExportResolutionPreset.Uhd4k, allowUpscale: false) == (1280, 720),
            "720p source does not artificially upscale under 4K preset by default");
        check(WallpaperHdExporter.ComputeOutputDimensions(1280, 720, ExportResolutionPreset.Uhd4k, allowUpscale: true) == (3840, 2160),
            "allowUpscale=true scales cleanly to 4K preserving 16:9 aspect ratio");
        check(WallpaperHdExporter.ComputeOutputDimensions(4000, 2000, ExportResolutionPreset.Custom, customW: 1000, customH: 1000) == (1000, 500),
            "Custom preset preserves 2:1 aspect ratio inside square bounding box");
        check(WallpaperHdExporter.ComputeRenderViewportDimensions(ExportResolutionPreset.Uhd4k) == (3840, 2160),
            "Render viewport dimensions return full 3840x2160 for 4K Scene/Web rendering");

        // Video candidate timestamp scheduling
        var ts0 = WallpaperHdExporter.ComputeCandidateTimestamps(0.0);
        check(ts0.Count == 1 && ts0[0] == 0.0, "0s video duration yields single [0.0] timestamp");

        var ts3 = WallpaperHdExporter.ComputeCandidateTimestamps(3.0);
        check(ts3.Count >= 3 && ts3[0] == 0.0 && ts3[^1] <= 3.0 && IsStrictlyIncreasing(ts3),
            "3s video yields ascending deduplicated timestamps clamped within 3.0s");

        var ts60 = WallpaperHdExporter.ComputeCandidateTimestamps(60.0);
        check(ts60.SequenceEqual([0.0, 2.0, 5.0, 10.0, 30.0]),
            "60s video schedules smart [0s, 2s, 5s, 10s, 30s] candidate timestamps");
    }

    private static void RunWicRoundTripAndWebChecks(string root, Action<bool, string> check)
    {
        // WIC PNG + Fant scaling + JPEG Q95 round-trip
        int srcW = 64, srcH = 32;
        byte[] bgra = new byte[srcW * srcH * 4];
        for (int y = 0; y < srcH; y++)
        {
            for (int x = 0; x < srcW; x++)
            {
                int o = (y * srcW + x) * 4;
                bgra[o] = (byte)(x * 4);       // B
                bgra[o + 1] = (byte)(y * 8);   // G
                bgra[o + 2] = 200;             // R
                bgra[o + 3] = 255;             // A
            }
        }

        string pngOut = Path.Combine(root, "roundtrip.png");
        var pngRes = WallpaperHdExporter.SaveBgraAsImageAsync(bgra, srcW, srcH, srcW, srcH, ExportImageFormat.Png, pngOut).GetAwaiter().GetResult();
        check(pngRes.ActualFormat == ExportImageFormat.Png && pngRes.Width == 64 && pngRes.Height == 32 && pngRes.FileSizeBytes > 0,
            "WIC PNG export succeeds with expected dimensions");
        check(WicImageCodec.TryDecodeImageBytesToBgra(File.ReadAllBytes(pngOut), null, out var decodedPng)
            && decodedPng.Width == 64 && decodedPng.Height == 32
            && decodedPng.Pixels.SequenceEqual(bgra),
            "WIC PNG round-trip is bit-exact lossless");

        string jpgOut = Path.Combine(root, "roundtrip_scaled.jpg");
        var jpgRes = WallpaperHdExporter.SaveBgraAsImageAsync(bgra, srcW, srcH, 32, 16, ExportImageFormat.Jpeg, jpgOut).GetAwaiter().GetResult();
        byte[] jpgBytes = File.ReadAllBytes(jpgOut);
        check(jpgRes.ActualFormat == ExportImageFormat.Jpeg && jpgRes.Width == 32 && jpgRes.Height == 16
            && jpgBytes.Length > 3 && jpgBytes[0] == 0xFF && jpgBytes[1] == 0xD8 && jpgBytes[2] == 0xFF
            && WicImageCodec.TryDecodeImageBytesToBgra(jpgBytes, null, out var decodedJpg)
            && decodedJpg.Width == 32 && decodedJpg.Height == 16,
            "WIC Fant downscale + JPEG Q95 round-trip produces valid JPEG at target dimensions");

        // WebP export succeeds natively or falls back cleanly to lossless PNG
        string webpOut = Path.Combine(root, "roundtrip.webp");
        var webpRes = WallpaperHdExporter.SaveBgraAsImageAsync(bgra, srcW, srcH, srcW, srcH, ExportImageFormat.Webp, webpOut).GetAwaiter().GetResult();
        check(File.Exists(webpRes.OutputPath) && webpRes.FileSizeBytes > 0
            && (webpRes.ActualFormat == ExportImageFormat.Webp
                || (webpRes.ActualFormat == ExportImageFormat.Png && webpRes.UsedWebpFallback && webpRes.OutputPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))),
            "WebP export succeeds natively or falls back cleanly to PNG with matching file extension");

        // SavePngOrConvertAsync helper for WebView2 offscreen captures
        string webCaptureOut = Path.Combine(root, "web_capture.jpg");
        var webRes = WallpaperHdExporter.SavePngOrConvertAsync(
            File.ReadAllBytes(pngOut), 32, 16, ExportImageFormat.Jpeg, webCaptureOut).GetAwaiter().GetResult();
        check(webRes.ActualFormat == ExportImageFormat.Jpeg && webRes.Width == 32 && webRes.Height == 16 && File.Exists(webCaptureOut),
            "SavePngOrConvertAsync resamples and converts WebView2 PNG capture to JPEG cleanly");

        // Type 1 Image wallpaper lossless passthrough
        string imgExportOut = Path.Combine(root, "img_passthrough.png");
        var imgRes = WallpaperHdExporter.ExportImageWallpaperAsync(
            pngOut, ExportResolutionPreset.Original, 0, 0, ExportImageFormat.Png, imgExportOut).GetAwaiter().GetResult();
        check(imgRes.Width == 64 && imgRes.Height == 32 && File.ReadAllBytes(imgExportOut).SequenceEqual(File.ReadAllBytes(pngOut)),
            "ExportImageWallpaperAsync performs lossless passthrough at Original size and matching format");

        // Type 4 Web wallpaper URI resolution + traversal rejection
        string webDir = Path.Combine(root, "web_wp");
        Directory.CreateDirectory(webDir);
        string htmlPath = Path.Combine(webDir, "index.html");
        File.WriteAllText(htmlPath, "<html><body>ok</body></html>");
        string webProject = Path.Combine(webDir, "project.json");
        File.WriteAllText(webProject, """{"type":"web","file":"index.html"}""");
        string? resolvedUri = WallpaperHdExporter.ResolveWebEntryUri(webProject);
        check(resolvedUri is not null && resolvedUri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) && resolvedUri.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase),
            "ResolveWebEntryUri returns clean file:/// URI for valid local web wallpaper");

        string evilWebDir = Path.Combine(root, "web_evil");
        Directory.CreateDirectory(evilWebDir);
        string evilProject = Path.Combine(evilWebDir, "project.json");
        File.WriteAllText(evilProject, """{"type":"web","file":"../web_wp/index.html"}""");
        check(WallpaperHdExporter.ResolveWebEntryUri(evilProject) is null,
            "ResolveWebEntryUri rejects path traversal escaping wallpaper directory");
    }

    private static void RunSceneHwndSafetyChecks(Action<bool, string> check)
    {
        var existingDesktop = new ScenePreviewWindowInfo(new nint(0x1001), WallpaperHdExporter.ScenePopoutWindowClass, "User Existing Popout");
        var newPreview = new ScenePreviewWindowInfo(new nint(0x2002), WallpaperHdExporter.ScenePopoutWindowClass, "WallArchivist-HdExport-abc");
        var unrelatedNew = new ScenePreviewWindowInfo(new nint(0x3003), WallpaperHdExporter.ScenePopoutWindowClass, "Other Window");

        nint foundExact = WallpaperHdExporter.FindNewPreviewWindow(
            [existingDesktop],
            [existingDesktop, unrelatedNew, newPreview],
            "WallArchivist-HdExport-abc");
        check(foundExact == new nint(0x2002),
            "FindNewPreviewWindow selects exact unique-title new preview HWND and ignores existing WE windows");

        nint foundUniqueFallback = WallpaperHdExporter.FindNewPreviewWindow(
            [existingDesktop],
            [existingDesktop, newPreview],
            "DifferentTitle");
        check(foundUniqueFallback == new nint(0x2002),
            "FindNewPreviewWindow falls back cleanly when exactly one new WPEOverlappedWallpaper HWND appeared");

        nint ignoredPreExisting = WallpaperHdExporter.FindNewPreviewWindow(
            [existingDesktop],
            [existingDesktop],
            "User Existing Popout");
        check(ignoredPreExisting == 0,
            "FindNewPreviewWindow never matches a pre-existing WE HWND");

        // Safe cleanup must NEVER include pre-existing HWNDs even if mistakenly passed as matchedTitleHwnd
        var cleanup = WallpaperHdExporter.ComputeSafeCleanupTargets(
            beforeHwnds: [new nint(0x1001), new nint(0x1005)],
            afterHwnds: [new nint(0x1001), new nint(0x1005), new nint(0x2002)],
            matchedTitleHwnd: new nint(0x1001));
        check(cleanup.Count == 1 && cleanup[0] == new nint(0x2002),
            "ComputeSafeCleanupTargets closes ONLY newly spawned preview HWNDs and protects existing WE windows");
    }

    // --- Synthetic Binary Fixture Builders ---

    private static void WriteSyntheticPkg(string path, string magic, IReadOnlyList<(string EntryPath, byte[] Data)> entries)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);

        byte[] magicBytes = Encoding.ASCII.GetBytes(magic);
        bw.Write(magicBytes.Length);
        bw.Write(magicBytes);
        bw.Write(entries.Count);

        int offset = 0;
        foreach (var (entryPath, data) in entries)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(entryPath);
            bw.Write(pathBytes.Length);
            bw.Write(pathBytes);
            bw.Write(offset);
            bw.Write(data.Length);
            offset += data.Length;
        }

        foreach (var (_, data) in entries)
            bw.Write(data);
    }

    private static byte[] BuildSyntheticTex(
        int texbVersion,
        TexPixelFormat format,
        int texW,
        int texH,
        int imgW,
        int imgH,
        byte[] payload,
        bool isLz4 = false,
        int uncompressedSize = 0,
        int freeImageFormat = -1,
        bool isVideoMp4 = false)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII);

        WriteNullTerminated(bw, "TEXV0005");
        WriteNullTerminated(bw, "TEXI0001");

        bw.Write((int)format);
        bw.Write(isVideoMp4 ? (1u << 5) : 0u);
        bw.Write(texW);
        bw.Write(texH);
        bw.Write(imgW);
        bw.Write(imgH);
        bw.Write(0u); // UnkInt0

        WriteNullTerminated(bw, $"TEXB000{texbVersion}");
        bw.Write(1); // imageCount
        if (texbVersion >= 3)
            bw.Write(freeImageFormat);
        if (texbVersion >= 4)
            bw.Write(isVideoMp4 ? 1 : 0);

        bw.Write(1); // mipmapCount
        bw.Write(texW);
        bw.Write(texH);
        if (texbVersion >= 2)
        {
            bw.Write(isLz4 ? 1 : 0);
            bw.Write(isLz4 ? uncompressedSize : payload.Length);
        }
        bw.Write(payload.Length);
        bw.Write(payload);

        return ms.ToArray();
    }

    private static byte[] BuildSyntheticTexV4Extended(int w, int h, byte[] rgbaPayload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII);

        WriteNullTerminated(bw, "TEXV0005");
        WriteNullTerminated(bw, "TEXI0001");
        bw.Write((int)TexPixelFormat.Rgba8888);
        bw.Write(0u);
        bw.Write(w);
        bw.Write(h);
        bw.Write(w);
        bw.Write(h);
        bw.Write(0u);

        WriteNullTerminated(bw, "TEXB0004");
        bw.Write(1);  // imageCount
        bw.Write(-1); // freeImageFormat
        bw.Write(0);  // isVideoMp4 = 0
        bw.Write(1);  // mipmapCount

        // V4 extended mip header: param1, param2, conditionJson\0, param3
        bw.Write(0);
        bw.Write(0);
        WriteNullTerminated(bw, "{\"lang\":\"en\"}");
        bw.Write(0);

        bw.Write(w);
        bw.Write(h);
        bw.Write(0); // isLz4
        bw.Write(rgbaPayload.Length);
        bw.Write(rgbaPayload.Length);
        bw.Write(rgbaPayload);
        return ms.ToArray();
    }

    private static void WriteNullTerminated(BinaryWriter bw, string ascii)
    {
        bw.Write(Encoding.ASCII.GetBytes(ascii));
        bw.Write((byte)0);
    }

    private static byte[] BuildSolidRgba(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] data = new byte[w * h * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = a;
        }
        return data;
    }

    private static byte[] BuildSolidBgra(int w, int h, byte b, byte g, byte r, byte a)
    {
        byte[] data = new byte[w * h * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = b;
            data[i + 1] = g;
            data[i + 2] = r;
            data[i + 3] = a;
        }
        return data;
    }

    private static bool IsStrictlyIncreasing(IReadOnlyList<double> values)
    {
        for (int i = 1; i < values.Count; i++)
            if (values[i] <= values[i - 1]) return false;
        return true;
    }

    private static bool ThrowsInvalidData(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }
}
