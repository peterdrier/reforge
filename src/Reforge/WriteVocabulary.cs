namespace Reforge;

/// <summary>
/// The method names the audit commands and the scorer read as EF writes. The groups are shared; each
/// consumer's policy is named separately because they differ on purpose — do not merge them.
/// </summary>
internal static class WriteVocabulary
{
    public static bool IsSaveChanges(string name) =>
        name is "SaveChanges" or "SaveChangesAsync";

    /// <summary>Set-based writes that hit the database without SaveChanges.</summary>
    public static bool IsBulkWrite(string name) =>
        name is "ExecuteDelete" or "ExecuteDeleteAsync"
                or "ExecuteUpdate" or "ExecuteUpdateAsync";

    /// <summary>Change-tracker mutations. Also names on lists and caches, so check the receiver.</summary>
    private static bool IsTrackedMutation(string name) =>
        name is "Add" or "AddAsync" or "AddRange" or "AddRangeAsync"
                or "Update" or "UpdateRange"
                or "Remove" or "RemoveRange";

    /// <summary><c>audit-surface</c>: every write, SaveChanges included, judged per call.</summary>
    public static bool IsAuditSurfaceWriteName(string name) =>
        IsTrackedMutation(name) || IsAuditSurfaceAlwaysWriteName(name);

    /// <summary><c>audit-surface</c>: names that are a write whatever the receiver is.</summary>
    public static bool IsAuditSurfaceAlwaysWriteName(string name) =>
        IsSaveChanges(name) || IsBulkWrite(name);

    /// <summary>
    /// <c>audit-downstream</c>: the verbs applied to a DbSet access chain. SaveChanges is left out
    /// because that command looks for it across the whole method body and then counts every access
    /// as a write.
    /// </summary>
    public static bool IsAuditDownstreamWriteName(string name) =>
        IsTrackedMutation(name) || IsBulkWrite(name);

    /// <summary>
    /// <c>ImplementationComplexity</c>: only calls that commit. Add/Update/Remove are left out
    /// because it matches names alone, and <c>List.Add</c> in a query is not a write.
    /// </summary>
    public static bool IsImplementationComplexityWriteCall(string name) =>
        IsSaveChanges(name) || IsBulkWrite(name);

    /// <summary>
    /// <c>audit-immutable</c>: DbSet calls that change an existing row one entity at a time. Inserts
    /// are what an append-only table is for.
    /// </summary>
    public static bool IsAuditImmutableMutationName(string name) =>
        name is "Remove" or "RemoveRange" or "Update";

    /// <summary><c>audit-immutable</c>: calls whose object initializers are inserts, not mutations.</summary>
    public static bool IsAuditImmutableInsertName(string name) =>
        name is "Add" or "AddRange" or "AddAsync";
}
