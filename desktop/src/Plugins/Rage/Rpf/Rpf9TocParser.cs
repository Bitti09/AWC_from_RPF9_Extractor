using System.Buffers.Binary;

namespace Awc.Plugin.Rage.Rpf;

/// <summary>One decoded member record from an RPF9 archive table of contents.</summary>
public sealed class Rpf9TocEntry
{
    public int Slot { get; init; }
    public ulong PathHash { get; init; }
    public long Offset { get; init; }
    public long Stored { get; init; }
    public long Size { get; init; }
    public byte Codec { get; init; }
    public bool IsResource { get; init; }
    public bool HasEncryption { get; init; }
    public byte[]? EncryptionDescriptor { get; init; }
    public bool HasChunks { get; init; }
    public uint Flags { get; init; }
    public int ResourceVersion { get; init; }
    public byte ExtensionCode { get; init; }
    public long SystemSize { get; init; }
    public long GraphicsSize { get; init; }
}

/// <summary>Parses the decrypted column-store table of contents of an RPF9 archive.</summary>
public static class Rpf9TocParser
{
    public const int DescriptorSize = 0x18;
    private const int DefaultDirectoryOffset = 0x170;
    private const int MaxTables = 32;

    public const ulong SlotTag = 0xB6F5BDB2C66DA2E9;
    public const ulong EntryTag = 0x33F70DFAF2C50989;
    public const ulong Entry16Tag = 0x4EAA16DD829995BC;
    public const ulong PathHashTag = 0x73BCB72DCE74F11F;
    public const ulong ResourceTag = 0xBA180AFB232D1B4B;
    public const ulong EncryptionTag = 0x286030A358A789FB;
    public const ulong ChunkTag = 0xE0C12D7A5D4884C5;

    private record struct TableDesc(ulong Tag, int Rows, int Offset, int Stride, int Flags)
    {
        public int DataOffset;
    }

    public static List<Rpf9TocEntry> Parse(ReadOnlySpan<byte> decoded, long dataStart, long archiveSize)
    {
        var result = new List<Rpf9TocEntry>();
        int directory = LocateDirectory(decoded);

        var tables = new List<TableDesc>();
        int slotIndex = -1;
        for (int k = 0; k < MaxTables; k++)
        {
            int at = directory + k * DescriptorSize;
            if (!TryReadDescriptor(decoded, at, out TableDesc table))
                break;
            tables.Add(table);
            if (table.Tag == SlotTag)
                slotIndex = k;
        }
        if (slotIndex < 0)
        {
            for (int k = tables.Count - 1; k >= 0; k--)
            {
                if (tables[k].Flags == 1)
                {
                    slotIndex = k;
                    break;
                }
            }
        }
        if (slotIndex < 0)
            return result;

        var columns = new List<TableDesc>();
        for (int k = 0; k < tables.Count; k++)
        {
            if (tables[k].Flags == 0)
                columns.Add(tables[k]);
        }
        if (columns.Count == 0)
            return result;

        int tableBase = directory + tables.Count * DescriptorSize;
        int maxRows = 0;
        foreach (TableDesc column in columns)
            maxRows = Math.Max(maxRows, column.Rows);
        int width = maxRows <= 0xFF ? 1 : maxRows <= 0xFFFF ? 2 : 4;
        if (!LayoutFits(decoded, tableBase, tables[slotIndex], columns, width))
        {
            foreach (int candidate in new[] { 1, 2, 4 })
            {
                if (candidate != width && LayoutFits(decoded, tableBase, tables[slotIndex], columns, candidate))
                {
                    width = candidate;
                    break;
                }
            }
        }

        int dataBase = TableDataBase(tableBase, tables[slotIndex].Rows, columns.Count, width);
        int entryColumn = -1, entry16Column = -1, resourceColumn = -1, pathHashColumn = -1;
        int encryptionColumn = -1, chunkColumn = -1;
        for (int c = 0; c < columns.Count; c++)
        {
            TableDesc column = columns[c];
            column.DataOffset = dataBase + column.Offset;
            columns[c] = column;
            if (column.Tag == EntryTag && column.Stride >= 0x18 && entryColumn < 0)
                entryColumn = c;
            else if (column.Tag == Entry16Tag && column.Stride >= 0x10 && entry16Column < 0)
                entry16Column = c;
            else if (column.Tag == ResourceTag && column.Stride >= 0x14 && resourceColumn < 0)
                resourceColumn = c;
            else if (column.Tag == PathHashTag && column.Stride >= 8 && pathHashColumn < 0)
                pathHashColumn = c;
            else if (column.Tag == EncryptionTag && encryptionColumn < 0)
                encryptionColumn = c;
            else if (column.Tag == ChunkTag && chunkColumn < 0)
                chunkColumn = c;
        }

        if (entryColumn < 0 && entry16Column < 0 && resourceColumn < 0)
            return result;
        if (entryColumn >= 0 && !ColumnFits(decoded, columns[entryColumn]))
            return result;
        if (entry16Column >= 0 && !ColumnFits(decoded, columns[entry16Column]))
            return result;
        if (resourceColumn >= 0 && !ColumnFits(decoded, columns[resourceColumn]))
            return result;

        TableDesc slots = tables[slotIndex];
        for (int slot = 0; slot < slots.Rows; slot++)
        {
            int entryRow = entryColumn < 0 ? -1 : ReadSlotIndex(decoded, tableBase, slot, entryColumn, columns.Count, width);
            int entry16Row = entry16Column < 0 ? -1 : ReadSlotIndex(decoded, tableBase, slot, entry16Column, columns.Count, width);
            int resourceRow = resourceColumn < 0 ? -1 : ReadSlotIndex(decoded, tableBase, slot, resourceColumn, columns.Count, width);

            long offset, stored, size, systemSize = 0, graphicsSize = 0;
            bool isResource;
            byte extension;
            uint flags;
            int resourceVersion = 0;

            if (entryRow >= 0 && entryColumn >= 0 && entryRow < columns[entryColumn].Rows)
            {
                TableDesc column = columns[entryColumn];
                int r = column.DataOffset + entryRow * column.Stride;
                if (r + 0x18 > decoded.Length)
                    continue;
                ulong q0 = BinaryPrimitives.ReadUInt64LittleEndian(decoded.Slice(r, 8));
                ulong q8 = BinaryPrimitives.ReadUInt64LittleEndian(decoded.Slice(r + 8, 8));
                ulong q10 = BinaryPrimitives.ReadUInt64LittleEndian(decoded.Slice(r + 16, 8));
                offset = (long)(q0 & 0xFFFFFFFFFF) << 4;
                stored = (long)(q8 & 0xFFFFFFFFFF) << 4;
                extension = (byte)((q0 >> 40) & 0xFF);
                flags = (uint)(q0 >> 32);
                size = (long)(q10 & 0xFFFFFFFFFFF);
                if (size <= 0 || size > (1L << 40))
                    size = stored;
                isResource = false;
            }
            else if (entry16Row >= 0 && entry16Column >= 0 && entry16Row < columns[entry16Column].Rows)
            {
                TableDesc column = columns[entry16Column];
                int r = column.DataOffset + entry16Row * column.Stride;
                if (r + 0x10 > decoded.Length)
                    continue;
                stored = (long)BinaryPrimitives.ReadUInt32LittleEndian(decoded.Slice(r, 4)) << 4;
                offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(decoded.Slice(r + 4, 4)) << 4;
                ulong q8 = BinaryPrimitives.ReadUInt64LittleEndian(decoded.Slice(r + 8, 8));
                size = (long)(q8 & 0xFFFFFFFFFFFF);
                extension = decoded[r + 0x0E];
                flags = decoded[r + 0x0F];
                if (size <= 0 || size > (1L << 40))
                    size = stored;
                isResource = false;
            }
            else if (resourceRow >= 0 && resourceColumn >= 0 && resourceRow < columns[resourceColumn].Rows)
            {
                TableDesc column = columns[resourceColumn];
                int r = column.DataOffset + resourceRow * column.Stride;
                if (r + 0x14 > decoded.Length)
                    continue;
                uint firstWord = BinaryPrimitives.ReadUInt32LittleEndian(decoded.Slice(r, 4));
                systemSize = firstWord & 0x7FFFFFF0;
                graphicsSize = BinaryPrimitives.ReadUInt32LittleEndian(decoded.Slice(r + 4, 4)) & 0xFFFFFFF0;
                stored = (long)BinaryPrimitives.ReadUInt32LittleEndian(decoded.Slice(r + 8, 4)) << 4;
                offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(decoded.Slice(r + 12, 4)) << 4;
                extension = decoded[r + 16];
                resourceVersion = extension;
                flags = firstWord & 0x8000000F;
                isResource = true;
                size = systemSize + graphicsSize;
            }
            else
            {
                continue;
            }

            if (offset < Math.Max(0x40, dataStart) || offset >= archiveSize)
                continue;
            stored = Math.Min(stored, archiveSize - offset);

            ulong pathHash = 0;
            if (pathHashColumn >= 0)
            {
                int row = ReadSlotIndex(decoded, tableBase, slot, pathHashColumn, columns.Count, width);
                TableDesc column = columns[pathHashColumn];
                if (row >= 0 && row < column.Rows &&
                    column.DataOffset + (long)(row + 1) * column.Stride <= decoded.Length)
                {
                    pathHash = BinaryPrimitives.ReadUInt64LittleEndian(decoded.Slice(column.DataOffset + row * column.Stride, 8));
                }
            }

            byte[]? encryption = null;
            if (encryptionColumn >= 0)
            {
                int row = ReadSlotIndex(decoded, tableBase, slot, encryptionColumn, columns.Count, width);
                TableDesc column = columns[encryptionColumn];
                if (row >= 0 && row < column.Rows && column.Stride >= 0x40 &&
                    column.DataOffset + (long)(row + 1) * column.Stride <= decoded.Length)
                {
                    encryption = decoded.Slice(column.DataOffset + row * column.Stride, 0x40).ToArray();
                }
            }

            bool hasChunks = chunkColumn >= 0 &&
                ReadSlotIndex(decoded, tableBase, slot, chunkColumn, columns.Count, width) >= 0;

            result.Add(new Rpf9TocEntry
            {
                Slot = slot,
                PathHash = pathHash,
                Offset = offset,
                Stored = stored,
                Size = size,
                Codec = extension,
                ExtensionCode = extension,
                IsResource = isResource,
                HasEncryption = encryption != null,
                EncryptionDescriptor = encryption,
                HasChunks = hasChunks,
                Flags = flags,
                ResourceVersion = resourceVersion,
                SystemSize = systemSize,
                GraphicsSize = graphicsSize,
            });
        }
        return result;
    }

    public static bool LooksLikeDescriptor(ReadOnlySpan<byte> data, int at)
    {
        if (at < 0 || at + DescriptorSize > data.Length)
            return false;
        ulong tag = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(at, 8));
        uint rows = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 8, 4));
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 12, 4));
        ushort stride = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at + 16, 2));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at + 18, 2));
        uint pad = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 20, 4));
        return tag != 0 && rows <= 4_000_000 && offset <= data.Length &&
               stride > 0 && stride <= 0x400 && flags <= 1 && pad == 0;
    }

    private static bool TryReadDescriptor(ReadOnlySpan<byte> data, int at, out TableDesc descriptor)
    {
        descriptor = default;
        if (!LooksLikeDescriptor(data, at))
            return false;
        descriptor = new TableDesc(
            BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(at, 8)),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 8, 4)),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 12, 4)),
            BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at + 16, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at + 18, 2)));
        return true;
    }

    private static int LocateDirectory(ReadOnlySpan<byte> data)
    {
        int fromSections = FindSectionDirectory(data);
        if (ContainsDirectory(data, fromSections))
            return fromSections;
        if (ContainsDirectory(data, DefaultDirectoryOffset))
            return DefaultDirectoryOffset;

        int slot = FindSlotDescriptor(data, 0, data.Length);
        if (slot < 0)
            return fromSections;
        while (slot - DescriptorSize >= 0 && LooksLikeDescriptor(data, slot - DescriptorSize))
            slot -= DescriptorSize;
        return slot;
    }

    private static int FindSectionDirectory(ReadOnlySpan<byte> data)
    {
        for (int offset = 0x08; offset + 8 <= data.Length && offset < 0x100; offset += 8)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
            if ((type >> 24) == 0x10 || type == 0)
                break;
            if ((type & 0xFFFF0000) != 0x00010000)
                continue;
            long target = offset + 0x18L + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            if (type == 0x00010009 && target > 0 && target < int.MaxValue - 16)
                return (int)((target + 15) & ~15L);
        }
        return DefaultDirectoryOffset;
    }

    private static bool ContainsDirectory(ReadOnlySpan<byte> data, int at)
    {
        for (int k = 0; k < MaxTables; k++)
        {
            int descriptorAt = at + k * DescriptorSize;
            if (!LooksLikeDescriptor(data, descriptorAt))
                return false;
            if (BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(descriptorAt, 8)) == SlotTag)
                return true;
        }
        return false;
    }

    private static int FindSlotDescriptor(ReadOnlySpan<byte> data, int from, int to)
    {
        to = Math.Min(to, data.Length);
        for (int at = (from + 7) & ~7; at + DescriptorSize <= to; at += 8)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(at, 8)) == SlotTag &&
                LooksLikeDescriptor(data, at))
            {
                return at;
            }
        }
        return -1;
    }

    private static int TableDataBase(int tableBase, int slots, int columns, int width)
    {
        long area = (long)slots * columns * width;
        return tableBase + (int)((area + 7) & ~7L);
    }

    private static bool ColumnFits(ReadOnlySpan<byte> data, TableDesc column) =>
        column.DataOffset >= 0 && column.DataOffset + (long)column.Rows * column.Stride <= data.Length;

    private static bool LayoutFits(ReadOnlySpan<byte> data, int tableBase, TableDesc slots,
        List<TableDesc> columns, int width)
    {
        int dataBase = TableDataBase(tableBase, slots.Rows, columns.Count, width);
        foreach (TableDesc column in columns)
        {
            if (dataBase + column.Offset + (long)column.Rows * column.Stride > data.Length)
                return false;
        }
        int sample = Math.Min(slots.Rows, 512);
        for (int slot = 0; slot < sample; slot++)
        {
            for (int c = 0; c < columns.Count; c++)
            {
                int row = ReadSlotIndex(data, tableBase, slot, c, columns.Count, width);
                if (row >= columns[c].Rows)
                    return false;
            }
        }
        return true;
    }

    private static int ReadSlotIndex(ReadOnlySpan<byte> data, int tableBase, int slot, int column,
        int columnCount, int width)
    {
        int at = tableBase + (slot * columnCount + column) * width;
        if (at < 0 || at + width > data.Length)
            return -1;
        if (width == 1)
            return data[at] == 0xFF ? -1 : data[at];
        if (width == 2)
        {
            ushort value = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at, 2));
            return value == 0xFFFF ? -1 : value;
        }
        uint value32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at, 4));
        return value32 == 0xFFFFFFFF || value32 > int.MaxValue ? -1 : (int)value32;
    }
}
