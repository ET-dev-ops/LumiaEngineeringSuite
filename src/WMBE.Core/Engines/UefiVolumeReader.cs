using System.Text;

namespace Wmbe.Core.Engines;

/// <summary>One EFI file inside a decompressed UEFI firmware volume: its name, payload offset and size.</summary>
public sealed record UefiVolumeFile(string? Name, int Type, int BinaryOffset, int Size);

/// <summary>
/// Reads the EFI files inside a Lumia <c>UEFI</c> partition: the outer firmware volume (the "_FVH"
/// header, 16-bit header checksum), the firmware-volume-image file whose GUID-defined section is an
/// LZMA-compressed inner volume, and the inner volume's named EFI files (description section 0x15, PE32
/// section 0x10 / raw section 0x19). Reimplemented from reverse-engineering WPinternals' <c>UEFI</c>
/// class; checksums are verified so a corrupt image is rejected rather than misread.
///
/// <para>The native unlock uses this for one fact: the size of <c>BootMgrApp.efi</c>, which estimates
/// the heap gap the custom-flash exploit must fill. Pure and unit-tested.</para>
/// </summary>
public static class UefiVolumeReader
{
    /// <summary>Parses a UEFI partition and returns the files of its decompressed inner volume.</summary>
    public static IReadOnlyList<UefiVolumeFile> ReadFiles(byte[] image)
    {
        int volumeOffset = FindAscii(image, "_FVH") - 0x28;
        if (volumeOffset < 0) throw new InvalidDataException("No firmware volume header (_FVH) found in the UEFI partition.");
        VerifyVolumeChecksum(image, volumeOffset);

        uint volumeSize = BitConverter.ToUInt32(image, volumeOffset + 0x20);
        int headerSize = BitConverter.ToUInt16(image, volumeOffset + 0x30);
        byte padding = (BitConverter.ToUInt32(image, volumeOffset + 0x2C) & 0x800) != 0 ? (byte)0xFF : (byte)0x00;

        // Find the FV_IMAGE file (type 0x0B) whose GUID-defined section holds the compressed inner volume.
        int fileOffset = volumeOffset + headerSize;
        int fileType;
        uint fileSize;
        while (true)
        {
            VerifyFileChecksum(image, fileOffset);
            fileType = image[fileOffset + 0x12];
            fileSize = ReadUInt24(image, fileOffset + 0x14);
            if (fileType == 0x0B) break;
            fileOffset = Align(volumeOffset + headerSize, fileOffset + (int)fileSize, 8);
            if (fileOffset >= volumeOffset + volumeSize) throw new InvalidDataException("No firmware-volume-image file found.");
        }

        // Its GUID-defined section (0x02) carries the LZMA-compressed inner volume.
        int sectionOffset = fileOffset + 0x18;
        int sectionHeaderSize;
        while (true)
        {
            int sectionType = image[sectionOffset + 0x03];
            int sectionSize = (int)ReadUInt24(image, sectionOffset);
            if (sectionType == 0x02)
            {
                sectionHeaderSize = BitConverter.ToUInt16(image, sectionOffset + 0x14);
                break;
            }
            sectionOffset = Align(fileOffset + 0x18, sectionOffset + sectionSize, 4);
            if (sectionOffset >= fileOffset + fileSize) throw new InvalidDataException("No GUID-defined section found in the firmware-volume file.");
        }
        int compressedOffset = sectionOffset + sectionHeaderSize;
        int compressedSize = (int)ReadUInt24(image, sectionOffset) - sectionHeaderSize;
        var inner = LzmaDecoder.Decompress(image, compressedOffset, compressedSize);

        // The inner image starts with sections; the FV_IMAGE section (0x17) holds the real volume.
        int innerSection = 0;
        while (true)
        {
            int type = inner[innerSection + 0x03];
            int size = (int)ReadUInt24(inner, innerSection);
            if (type == 0x17) break;
            innerSection = Align(fileOffset + 0x18, innerSection + size, 4);
            if (innerSection >= inner.Length) throw new InvalidDataException("No firmware-volume-image section in the decompressed volume.");
        }
        int innerVolume = innerSection + 4;
        if (Ascii(inner, innerVolume + 0x28, 4) != "_FVH") throw new InvalidDataException("The decompressed volume has no _FVH header.");
        VerifyVolumeChecksum(inner, innerVolume);

        int innerHeaderSize = BitConverter.ToUInt16(inner, innerVolume + 0x30);
        int innerVolumeSize = BitConverter.ToInt32(inner, innerVolume + 0x20);

        var files = new List<UefiVolumeFile>();
        int offset = innerVolume + innerHeaderSize;
        while (offset + 0x18 < innerVolume + innerVolumeSize)
        {
            bool hasContent = false;
            for (int i = 0; i < 0x18; i++) if (inner[offset + i] != padding) { hasContent = true; break; }
            if (!hasContent) break;

            uint size = ReadUInt24(inner, offset + 0x14);
            if (offset + size >= innerVolume + innerVolumeSize) break;
            VerifyFileChecksum(inner, offset);

            string? name = null;
            int type = inner[offset + 0x12];
            int binaryOffset = -1, binarySize = 0;
            int section = offset + 0x18;
            while (section < offset + size)
            {
                int sectionType = inner[section + 0x03];
                int sectionSize = (int)ReadUInt24(inner, section);
                if (sectionType == 0x15)
                    name = Encoding.Unicode.GetString(inner, section + 4, sectionSize - 4).TrimEnd('\0', ' ');
                else if (sectionType is 0x10 or 0x19)
                {
                    binaryOffset = section + 4;
                    binarySize = sectionSize - 4;
                }
                section = Align(offset + 0x18, section + sectionSize, 4);
            }
            if (binaryOffset >= 0) files.Add(new UefiVolumeFile(name, type, binaryOffset, binarySize));
            offset = Align(innerVolume + innerHeaderSize, offset + (int)size, 8);
        }
        return files;
    }

    /// <summary>Returns the raw bytes of the named file (name matched case-insensitively, substring allowed).</summary>
    public static byte[] GetFile(byte[] image, string nameContains)
    {
        var files = ReadFiles(image);
        var file = files.FirstOrDefault(f => f.Name?.Contains(nameContains, StringComparison.OrdinalIgnoreCase) == true)
                   ?? throw new InvalidDataException($"\"{nameContains}\" wasn't found in the UEFI volume.");
        var inner = file.BinaryOffset;
        // The offsets refer to the decompressed volume, which ReadFiles decoded; re-read it for the bytes.
        return ReadFilesWithImage(image).Image[inner..(inner + file.Size)];
    }

    /// <summary>Returns the size of the named file's payload (e.g. "BootMgrApp").</summary>
    public static int GetFileSize(byte[] image, string nameContains)
    {
        var file = ReadFiles(image).FirstOrDefault(f => f.Name?.Contains(nameContains, StringComparison.OrdinalIgnoreCase) == true)
                   ?? throw new InvalidDataException($"\"{nameContains}\" wasn't found in the UEFI volume.");
        return file.Size;
    }

    private static (byte[] Image, IReadOnlyList<UefiVolumeFile> Files) ReadFilesWithImage(byte[] image)
    {
        // Decode once and keep the inner image so callers can slice file payloads out of it.
        var files = ReadFiles(image);
        return (DecompressInner(image), files);
    }

    private static byte[] DecompressInner(byte[] image)
    {
        int volumeOffset = FindAscii(image, "_FVH") - 0x28;
        int headerSize = BitConverter.ToUInt16(image, volumeOffset + 0x30);
        int fileOffset = volumeOffset + headerSize;
        while (image[fileOffset + 0x12] != 0x0B)
            fileOffset = Align(volumeOffset + headerSize, fileOffset + (int)ReadUInt24(image, fileOffset + 0x14), 8);
        int sectionOffset = fileOffset + 0x18;
        while (image[sectionOffset + 0x03] != 0x02)
            sectionOffset = Align(fileOffset + 0x18, sectionOffset + (int)ReadUInt24(image, sectionOffset), 4);
        int sectionHeaderSize = BitConverter.ToUInt16(image, sectionOffset + 0x14);
        int compressedOffset = sectionOffset + sectionHeaderSize;
        int compressedSize = (int)ReadUInt24(image, sectionOffset) - sectionHeaderSize;
        return LzmaDecoder.Decompress(image, compressedOffset, compressedSize);
    }

    // ---------------------------------------------------------------- helpers

    private static int FindAscii(byte[] data, string text)
    {
        var needle = Encoding.ASCII.GetBytes(text);
        for (int i = 0; i + needle.Length <= data.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++) if (data[i + j] != needle[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }

    private static string Ascii(byte[] data, int offset, int length) => Encoding.ASCII.GetString(data, offset, length);

    private static uint ReadUInt24(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16));

    private static int Align(int baseOffset, int offset, int alignment)
    {
        int relative = offset - baseOffset;
        int mod = relative % alignment;
        return mod == 0 ? offset : offset + alignment - mod;
    }

    private static void VerifyVolumeChecksum(byte[] image, int offset)
    {
        int headerSize = BitConverter.ToUInt16(image, offset + 0x30);
        ushort stored = BitConverter.ToUInt16(image, offset + 0x32);
        int sum = 0;
        for (int i = 0; i < headerSize; i += 2)
        {
            ushort word = BitConverter.ToUInt16(image, offset + i);
            if (i == 0x32) word = 0;
            sum = (sum + word) & 0xFFFF;
        }
        if (((sum + stored) & 0xFFFF) != 0)
            throw new InvalidDataException("Firmware volume header checksum mismatch.");
    }

    private static void VerifyFileChecksum(byte[] image, int offset)
    {
        const int headerSize = 0x18;
        uint fileSize = ReadUInt24(image, offset + 0x14);
        byte storedHeader = image[offset + 0x10];
        int sum = 0;
        for (int i = 0; i < headerSize - 1; i++) sum += image[offset + i];
        sum -= image[offset + 0x10];
        if (((storedHeader + sum) & 0xFF) != 0)
            throw new InvalidDataException("EFI file header checksum mismatch.");

        byte attributes = image[offset + 0x13];
        if ((attributes & 0x40) != 0)
        {
            int fileSum = 0;
            for (uint i = 0; i < fileSize - headerSize; i++) fileSum += image[offset + headerSize + i];
            if (((image[offset + 0x11] + fileSum) & 0xFF) != 0)
                throw new InvalidDataException("EFI file content checksum mismatch.");
        }
        else if (image[offset + 0x11] is not (0xAA or 0x55))
            throw new InvalidDataException("EFI file has an invalid fixed checksum.");
    }
}
