using System.Text;
using System.Xml.Linq;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Reads a WIM/ESD/SWM image's edition list straight from the embedded XML metadata resource in the
/// file header — without DISM and without administrator rights. This lets the deployment pre-flight
/// validate an image's architecture even when LES is running per-user (DISM's Get-WindowsImage
/// requires elevation even to read). It is strictly read-only and never modifies the image.
///
/// WIM header layout (little-endian): magic "MSWIM\0\0\0" at 0; image count at 44; the XML-data
/// resource header (RESHDR, 24 bytes) at offset 72 — 7-byte size + 1-byte flags, then 8-byte file
/// offset, then 8-byte uncompressed size. The XML itself is UTF-16LE. Compressed XML resources
/// (rare) are not handled here; the caller falls back to DISM in that case.
/// </summary>
public static class WimMetadataReader
{
    public sealed record Result(bool Ok, string? Error, List<WimEditionInfo> Editions);

    private const int XmlReshdrOffset = 72;
    private const byte FlagCompressed = 0x04;

    public static Result Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return new Result(false, "File not found.", new());

            byte[] header = new byte[96];
            long xmlOffset; long xmlSize; byte flags;
            using (var fs = File.OpenRead(path))
            {
                if (fs.Length < 96) return new Result(false, "File too small to be a WIM.", new());
                ReadExactly(fs, header, 96);

                if (!(header[0] == 'M' && header[1] == 'S' && header[2] == 'W' && header[3] == 'I' && header[4] == 'M'))
                    return new Result(false, "Not a WIM image (missing MSWIM signature).", new());

                ulong sizeFlags = BitConverter.ToUInt64(header, XmlReshdrOffset);
                flags = (byte)(sizeFlags >> 56);
                xmlSize = (long)(sizeFlags & 0x00FF_FFFF_FFFF_FFFF);
                xmlOffset = BitConverter.ToInt64(header, XmlReshdrOffset + 8);

                if ((flags & FlagCompressed) != 0)
                    return new Result(false, "XML metadata is compressed; DISM is required to read it.", new());
                if (xmlOffset <= 0 || xmlSize <= 0 || xmlOffset + xmlSize > fs.Length)
                    return new Result(false, "XML metadata resource is invalid.", new());

                var buf = new byte[xmlSize];
                fs.Seek(xmlOffset, SeekOrigin.Begin);
                ReadExactly(fs, buf, (int)xmlSize);

                var xml = Encoding.Unicode.GetString(buf).TrimStart('﻿').Trim();
                var editions = ParseXml(xml);
                return editions.Count > 0
                    ? new Result(true, null, editions)
                    : new Result(false, "No <IMAGE> entries found in the WIM metadata.", editions);
            }
        }
        catch (Exception ex)
        {
            return new Result(false, ex.Message, new());
        }
    }

    /// <summary>Parses the WIM XML string into editions. Pure — unit-testable with a sample string.</summary>
    public static List<WimEditionInfo> ParseXml(string xml)
    {
        var list = new List<WimEditionInfo>();
        if (string.IsNullOrWhiteSpace(xml)) return list;

        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch { return list; }

        var root = doc.Root;
        if (root is null) return list;

        foreach (var img in root.Elements("IMAGE"))
        {
            var e = new WimEditionInfo();

            var idxAttr = img.Attribute("INDEX")?.Value;
            if (int.TryParse(idxAttr, out var idx)) e.Index = idx;

            e.Name = img.Element("NAME")?.Value ?? img.Element("DISPLAYNAME")?.Value ?? $"Image {e.Index}";
            e.Description = img.Element("DESCRIPTION")?.Value ?? img.Element("DISPLAYDESCRIPTION")?.Value;

            if (long.TryParse(img.Element("TOTALBYTES")?.Value, out var bytes)) e.SizeBytes = bytes;

            var win = img.Element("WINDOWS");
            if (win is not null)
            {
                var archRaw = win.Element("ARCH")?.Value;
                e.ArchitectureRaw = archRaw;
                if (int.TryParse(archRaw, out var archCode)) e.Architecture = ImageEngine.MapArch(archCode);

                e.Edition = win.Element("EDITIONID")?.Value;
                e.InstallationType = win.Element("INSTALLATIONTYPE")?.Value;

                var ver = win.Element("VERSION");
                if (ver is not null)
                {
                    var major = ver.Element("MAJOR")?.Value;
                    var minor = ver.Element("MINOR")?.Value;
                    var build = ver.Element("BUILD")?.Value;
                    e.Build = build;
                    if (major is not null) e.Version = $"{major}.{minor ?? "0"}.{build ?? "0"}";
                }
            }

            list.Add(e);
        }

        return list.OrderBy(e => e.Index).ToList();
    }

    private static void ReadExactly(Stream s, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buffer, read, count - read);
            if (n <= 0) throw new EndOfStreamException("Unexpected end of WIM while reading header/metadata.");
            read += n;
        }
    }
}
