namespace SwSearch.App;

/// <summary>
/// One column of the desktop native result list. The id doubles as the
/// Broker sort key, so every column here is sorted by the complete Broker
/// query (never by the locally loaded page).
/// </summary>
internal sealed record NativeResultColumnDefinition(
    string Id,
    string Label,
    int MinimumWidth,
    int Weight);

/// <summary>
/// The five desktop result columns. Unlike the ExplorerBrowser surface (which
/// can only show file-system Shell properties), the virtual list renders the
/// per-query hit attribution directly in every row: the matched property name
/// and the matched property value.
/// </summary>
internal static class NativeResultColumnContract
{
    private static readonly NativeResultColumnDefinition[] Definitions =
    [
        new("fileName", "文件名", 140, 28),
        new("kind", "文件类型", 64, 10),
        new("matchedProperty", "命中属性名", 90, 15),
        new("matchedValue", "命中属性值", 100, 19),
        new("directory", "所在文件夹", 140, 28),
    ];

    internal static IReadOnlyList<NativeResultColumnDefinition> Columns => Definitions;

    internal static int IndexOf(string id)
    {
        for (var index = 0; index < Definitions.Length; index++)
        {
            if (string.Equals(Definitions[index].Id, id, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }
}
