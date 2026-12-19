namespace Scadex.Modules.Modbus;

/// <summary>A tag in the plan: the tag's public id and where it lives.</summary>
internal sealed record PlannedTag(string TagId, ModbusBinding Binding);

/// <summary>One request's worth of addresses: a run of one area of one device, with the tags that read from it.</summary>
internal sealed class ReadGroup(byte unit, ModbusArea area, int start)
{
    public byte Unit { get; } = unit;
    public ModbusArea Area { get; } = area;
    public int Start { get; } = start;
    public int End { get; set; } = start;
    public List<PlannedTag> Tags { get; } = [];

    /// <summary>Addresses the request covers.</summary>
    public int Count => End - Start + 1;

    /// <summary>When a group the device refused may be tried again; not before then.</summary>
    public DateTimeOffset RetryAt { get; set; }
}

/// <summary>
/// Works out the fewest requests that read every tag: tags next to each other (or within <c>gap</c> unused addresses) in the same
/// area of the same device are read together, up to the most one request may carry. A request that the device refused is split
/// by the caller into one request per tag, so the tags that were fine keep working while the one that was wrong is found.
/// </summary>
internal static class ModbusPlanner
{
    /// <summary>The most bits one read asks for, whatever the register limit says: a device that takes 100 registers takes 1600 bits.</summary>
    private const int BitsPerRegister = 16;

    public static List<ReadGroup> Plan(
        IEnumerable<PlannedTag> tags,
        byte defaultUnit,
        int maxRegisters,
        int gap,
        ISet<string>? alone = null)
    {
        maxRegisters = Math.Clamp(maxRegisters, 1, ModbusTcpClient.MaxReadRegisters);
        gap = Math.Max(0, gap);
        var groups = new List<ReadGroup>();

        foreach (var lane in tags.GroupBy(tag => (Unit: tag.Binding.UnitId ?? defaultUnit, tag.Binding.Area)).OrderBy(lane => lane.Key.Unit).ThenBy(lane => lane.Key.Area))
        {
            var limit = lane.Key.Area.IsBits() ? Math.Min(ModbusTcpClient.MaxReadBits, maxRegisters * BitsPerRegister) : maxRegisters;
            ReadGroup? open = null;
            foreach (var tag in lane.OrderBy(tag => tag.Binding.Address).ThenByDescending(tag => tag.Binding.Last))
            {
                var binding = tag.Binding;
                var isolated = alone?.Contains(tag.TagId) == true;
                var fits = open is not null
                    && !isolated
                    && !(open.Tags.Count == 1 && alone?.Contains(open.Tags[0].TagId) == true)
                    && binding.Address <= open.End + 1 + gap
                    && Math.Max(open.End, binding.Last) - open.Start + 1 <= limit;
                if (!fits)
                {
                    open = new ReadGroup(lane.Key.Unit, lane.Key.Area, binding.Address);
                    groups.Add(open);
                }
                open!.End = Math.Max(open.End, binding.Last);
                open.Tags.Add(tag);
            }
        }
        return groups;
    }
}
