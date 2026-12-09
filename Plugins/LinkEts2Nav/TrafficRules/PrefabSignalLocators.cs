using System.Buffers.Binary;
using TruckLib;

namespace LinkEts2Nav.Map;

internal readonly record struct PrefabSignalMetadata(ulong Variant, string Model);

internal static class PrefabSignalLocators
{
    internal const ulong VariantFlag = 1UL << 63;

    internal static (ulong Variant, string Override) Selection(Token value)
        => (value.Value & VariantFlag) != 0 ? (value.Value & ~VariantFlag, "") : (0, value.ToString());

    internal static PrefabSignalMetadata[] Read(ReadOnlySpan<byte> ppd, int count)
    {
        if (count == 0) return [];
        const int tablePointer = 60;
        const int locatorSize = 84;
        const int modelOffset = 64;
        const int variantOffset = 72;
        if (ppd.Length < tablePointer + sizeof(int) || BinaryPrimitives.ReadInt32LittleEndian(ppd) != 25)
            throw new InvalidDataException("Expected the PPD v25 semaphore table.");
        int table = BinaryPrimitives.ReadInt32LittleEndian(ppd[tablePointer..]);
        if (table <= 0 || table + (long)count * locatorSize > ppd.Length)
            throw new InvalidDataException("The semaphore table lies outside the PPD resource.");

        var locators = new PrefabSignalMetadata[count];
        for (int i = 0; i < count; i++)
        {
            var locator = ppd.Slice(table + i * locatorSize, locatorSize);
            var model = new Token { Value = BinaryPrimitives.ReadUInt64LittleEndian(locator[modelOffset..]) };
            locators[i] = new(BinaryPrimitives.ReadUInt64LittleEndian(locator[variantOffset..]) & ~VariantFlag, model.ToString());
        }
        return locators;
    }
}
