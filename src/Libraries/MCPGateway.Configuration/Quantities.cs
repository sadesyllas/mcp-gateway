using System.Globalization;

namespace MCPGateway.Configuration;

internal static class Quantities
{
    internal static TimeSpan Duration(Field field, TimeSpan fallback, bool timer = false)
    {
        if (field.Missing)
            return fallback;
        var (number, unit) = Split(field);
        var scale = unit switch
        {
            "ms" => TimeSpan.TicksPerMillisecond,
            "s" => TimeSpan.TicksPerSecond,
            "m" => TimeSpan.TicksPerMinute,
            "h" => TimeSpan.TicksPerHour,
            "d" => TimeSpan.TicksPerDay,
            _ => throw field.Error("expected ms, s, m, h or d")
        };
        var maximum = timer ? (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond : long.MaxValue;
        return number <= maximum / scale ? TimeSpan.FromTicks(number * scale) : throw field.Error("duration too large");
    }

    internal static int Bytes(Field field)
    {
        if (field.Missing)
            return 4194304;
        var (number, unit) = Split(field);
        var scale = unit switch
        {
            "B" => 1,
            "KiB" => 1024,
            "MiB" => 1048576,
            _ => throw field.Error("expected B, KiB or MiB")
        };
        return number <= int.MaxValue / scale ? (int)number * scale : throw field.Error("size too large");
    }

    private static (long Number, string Unit) Split(Field field)
    {
        var value = field.Token();
        var index = 0;
        while (index < value.Length && char.IsAsciiDigit(value[index]))
            index++;
        if (value.StartsWith('0') || !long.TryParse(value.AsSpan(0, index), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw field.Error("expected positive integer and unit");
        return (number, value[index..]);
    }
}
