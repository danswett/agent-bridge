namespace AgentBridge.Quality;

// catalog.yml's ring filter, FullyQualifiedName~TypedDelivery, picks every typed-delivery test; that same test is never
// retried or re-run (#4791, #9008). VSTest's ~ is a case-insensitive contains.
static class TypedDeliveryRing
{
    internal const string Name = "TypedDelivery";
    internal static bool Selects(string fullyQualifiedName) => fullyQualifiedName.Contains(Name, StringComparison.OrdinalIgnoreCase);
}
