namespace Prism;

internal static class LimitRefresh
{
    internal static async Task<T> Read<T>(Func<Task<T>> query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await query(); }
        catch (Exception ex) when (ex is IOException or TimeoutException or PrismException { Temporary: true })
        {
            await Task.Delay(750, token);
            token.ThrowIfCancellationRequested();
            return await query();
        }
    }

    internal static string? Notice(bool expanded, Usage? usage, string? error)
    {
        if (!expanded || error == null) return null;
        return usage?.Hours == null && usage?.Week == null
            ? error
            : "Не удалось обновить. Показаны последние полученные данные.";
    }
}
