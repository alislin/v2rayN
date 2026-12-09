using ServiceLib.Models.Dto;
using ServiceLib.Models.Entities;

namespace v2rayN.LocalApi;

public enum ResolveError
{
    None,
    NotFound,
    Ambiguous
}

/// <summary>
/// target resolution shared by node.select / route.set (spec §3 R2/R3):
/// id exact → remarks exact (multiple equal remarks → ambiguous) → unique remarks substring.
/// </summary>
public static class TargetResolver
{
    public static (ResolveError Error, ProfileItemModel? Model, RoutingItem? Routing) ResolveNode(
        string target, IEnumerable<ProfileItemModel> models)
    {
        var list = models.ToList();

        // 1. indexId exact
        var byId = list.FirstOrDefault(t => t.IndexId == target);
        if (byId is not null)
        {
            return (ResolveError.None, byId, null);
        }

        // 2. remarks exact (multiple equal remarks → ambiguous)
        var exact = list.Where(t => t.Remarks == target).ToList();
        if (exact.Count > 1)
        {
            return (ResolveError.Ambiguous, null, null);
        }
        if (exact.Count == 1)
        {
            return (ResolveError.None, exact[0], null);
        }

        // 3. unique remarks substring
        var contains = list.Where(t => t.Remarks?.Contains(target, StringComparison.Ordinal) == true).ToList();
        if (contains.Count > 1)
        {
            return (ResolveError.Ambiguous, null, null);
        }
        if (contains.Count == 1)
        {
            return (ResolveError.None, contains[0], null);
        }

        return (ResolveError.NotFound, null, null);
    }

    public static (ResolveError Error, ProfileItemModel? Model, RoutingItem? Routing) ResolveRouting(
        string target, IEnumerable<RoutingItem> routings)
    {
        var list = routings.ToList();

        // 1. id exact
        var byId = list.FirstOrDefault(t => t.Id == target);
        if (byId is not null)
        {
            return (ResolveError.None, null, byId);
        }

        // 2. remarks exact
        var exact = list.Where(t => t.Remarks == target).ToList();
        if (exact.Count > 1)
        {
            return (ResolveError.Ambiguous, null, null);
        }
        if (exact.Count == 1)
        {
            return (ResolveError.None, null, exact[0]);
        }

        // 3. unique remarks substring
        var contains = list.Where(t => t.Remarks?.Contains(target, StringComparison.Ordinal) == true).ToList();
        if (contains.Count > 1)
        {
            return (ResolveError.Ambiguous, null, null);
        }
        if (contains.Count == 1)
        {
            return (ResolveError.None, null, contains[0]);
        }

        return (ResolveError.NotFound, null, null);
    }
}
