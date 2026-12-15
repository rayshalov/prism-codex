using System.Text.Json;

namespace Prism;

// Display data only. Keep the two reset windows independent.
internal sealed class LimitCache(string directory)
{
    private readonly string path = Path.Combine(directory, "limits-v1.json");
    private record Sample(Limit? Hours, Limit? Week);
    private Dictionary<string, Sample> samples = [];

    internal void Load()
    {
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: < 1048576 })
                samples = JsonSerializer.Deserialize<Dictionary<string, Sample>>(File.ReadAllBytes(path)) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal Usage Update(string id, Usage? fresh, string? previousPlan, DateTimeOffset now)
    {
        var old = samples.GetValueOrDefault(id);
        bool changedPlan = fresh?.Plan != null && previousPlan != null && fresh.Plan != previousPlan;
        Limit? Merge(Limit? value, Limit? saved, TimeSpan duration)
        {
            if (value != null) return value.Reset <= now ? null : value;
            if (changedPlan || saved?.CachedAt is not DateTimeOffset time || time > now ||
                saved.Remaining is not (>= 0 and <= 100)) return null;
            return saved.Reset is DateTimeOffset reset && reset > now && reset <= time + duration + TimeSpan.FromMinutes(5)
                ? saved : null;
        }
        var hours = Merge(fresh?.Hours, old?.Hours, TimeSpan.FromHours(5));
        var week = Merge(fresh?.Week, old?.Week, TimeSpan.FromDays(7));
        Limit? Stamp(Limit? value) => value?.Reset == null ? null : value with { CachedAt = value.CachedAt ?? now };
        samples[id] = new(Stamp(hours), Stamp(week));
        return new(hours, week, fresh?.Plan ?? previousPlan,
            fresh == null || hours?.CachedAt != null || week?.CachedAt != null || (hours == null && week == null));
    }

    internal void Save(IEnumerable<string> ids)
    {
        var keep = ids.ToHashSet();
        foreach (var key in samples.Keys.Except(keep).ToArray()) samples.Remove(key);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(samples));
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
