namespace Wmbe.Core.Engines;

/// <summary>
/// Reads the numeric product version out of a PE/COFF image's version resource (VS_FIXEDFILEINFO), the
/// way WPinternals identifies the OS build of <c>mobilestartup.efi</c> when matching patch definitions.
/// Handles both PE32 and PE32+ (ARM/ARM64 EFI images are PE32). Pure; the image is never executed.
/// </summary>
public static class PeVersionReader
{
    /// <summary>Returns "a.b.c.d" from VS_FIXEDFILEINFO's product version; throws when the image has none.</summary>
    public static string GetProductVersion(byte[] pe)
    {
        if (pe is null || pe.Length < 0x40 || pe[0] != 'M' || pe[1] != 'Z')
            throw new InvalidDataException("Not a PE image (missing MZ signature).");
        int peHeader = BitConverter.ToInt32(pe, 0x3C);
        if (peHeader + 24 > pe.Length || pe[peHeader] != 'P' || pe[peHeader + 1] != 'E')
            throw new InvalidDataException("Not a PE image (missing PE signature).");

        int coff = peHeader + 4;
        int optional = coff + 20;
        int magic = BitConverter.ToUInt16(pe, optional);
        int dirBase = magic == 0x20B ? optional + 112 : optional + 96; // PE32+ : PE32
        if (dirBase + 8 * 3 > pe.Length) throw new InvalidDataException("PE optional header is truncated.");
        uint resourceRva = BitConverter.ToUInt32(pe, dirBase + 8 * 2);
        if (resourceRva == 0) throw new InvalidDataException("The PE image has no resource table.");

        int sectionCount = BitConverter.ToUInt16(pe, coff + 2);          // COFF +2  = NumberOfSections
        int sectionTable = optional + BitConverter.ToUInt16(pe, coff + 16); // COFF +16 = SizeOfOptionalHeader

        int RvaToOffset(uint rva)
        {
            for (int i = 0; i < sectionCount; i++)
            {
                int s = sectionTable + i * 40;
                uint size = BitConverter.ToUInt32(pe, s + 8);
                uint addr = BitConverter.ToUInt32(pe, s + 12);
                uint raw = BitConverter.ToUInt32(pe, s + 20);
                if (rva >= addr && rva < addr + size) return (int)(raw + (rva - addr));
            }
            throw new InvalidDataException($"RVA 0x{rva:X} isn't inside any PE section.");
        }

        int resBase = RvaToOffset(resourceRva);

        // Resource directory: RT_VERSION (16) → first name → first language → data entry.
        // Entry = (u32 name/id, u32 value); bit31 of value set = subdirectory, offset from the table base.
        int FindVersionType(int dir)
        {
            int named = BitConverter.ToUInt16(pe, dir + 12);
            int ids = BitConverter.ToUInt16(pe, dir + 14);
            for (int i = 0; i < named + ids; i++)
            {
                int entry = dir + 16 + i * 8;
                uint name = BitConverter.ToUInt32(pe, entry);
                if ((name & 0x80000000) == 0 && name == 16) return entry;
            }
            throw new InvalidDataException("No RT_VERSION resource in the PE image.");
        }

        int Descend(int entry) => resBase + (int)(BitConverter.ToUInt32(pe, entry + 4) & 0x7FFFFFFF);

        int nameDir = Descend(FindVersionType(resBase));
        int langDir = Descend(nameDir + 16);
        int dataEntry = Descend(langDir + 16);

        uint versionRva = BitConverter.ToUInt32(pe, dataEntry);
        uint versionSize = BitConverter.ToUInt32(pe, dataEntry + 4);
        int versionOffset = RvaToOffset(versionRva);

        // VS_VERSIONINFO begins with a header and the variable-length "VS_VERSION_INFO" key; the
        // VS_FIXEDFILEINFO that follows is 4-byte aligned and starts with the 0xFEEF04BD signature
        // (normally at offset 0x28, but padding varies). Scan the resource's own bytes for it.
        int limit = Math.Min(pe.Length - 4, versionOffset + (int)Math.Min(versionSize == 0 ? 0x200u : versionSize, 0x400u));
        int sig = -1;
        for (int p = versionOffset; p <= limit; p += 4)
            if (BitConverter.ToUInt32(pe, p) == 0xFEEF04BD) { sig = p; break; }
        if (sig < 0 || sig + 24 > pe.Length) throw new InvalidDataException("No VS_FIXEDFILEINFO in the version resource.");

        uint ms = BitConverter.ToUInt32(pe, sig + 16);   // dwProductVersionMS
        uint ls = BitConverter.ToUInt32(pe, sig + 20);   // dwProductVersionLS
        return $"{ms >> 16}.{ms & 0xFFFF}.{ls >> 16}.{ls & 0xFFFF}";
    }
}
