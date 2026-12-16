namespace CopilotBridge.Cli.Hosting.ClientConfig;

/// <summary>
/// The result of a configurator's <c>PlanAsync</c> step: the exact bytes that
/// <c>Apply</c> will write, plus enough metadata to print a useful <c>--dry-run</c>.
/// Planning does not write the client file, which makes <c>--dry-run</c>
/// free and idempotence testable (same inputs → same <see cref="NewContent"/>).
/// </summary>
/// <param name="ClientId">The configurator that produced this plan (e.g.
/// <c>"claude-code"</c>).</param>
/// <param name="Scope">The scope this plan targets.</param>
/// <param name="TargetPath">Absolute path of the file that will be created or
/// modified.</param>
/// <param name="NewContent">The full intended file content after the surgical
/// merge.</param>
/// <param name="OriginalContent">The current file content, or <c>null</c> if the
/// file does not yet exist. Used to detect a no-op (identical content → nothing to
/// write) and to decide whether a backup is needed.</param>
/// <param name="Summary">Human-readable lines describing what the plan changes,
/// shown under <c>--dry-run</c>.</param>
/// <param name="CompletionExitCode">Nonzero when safe files can be installed but
/// configuration still needs an explicitly reported follow-up.</param>
/// <param name="ReadGuards">Files read during planning that must remain unchanged
/// even when no write is planned for them.</param>
internal sealed record ConfigPlan(
    string ClientId,
    ConfigScope Scope,
    string TargetPath,
    string NewContent,
    string? OriginalContent,
    IReadOnlyList<string> Summary,
    ConfigPlan? Companion = null,
    int CompletionExitCode = 0,
    IReadOnlyList<(string Path, string? Content)>? ReadGuards = null)
{
    internal bool RequiresValidation => ReadGuards is { Count: > 0 };
    /// <summary>True when the target file already exists with identical content —
    /// applying is a no-op and needs no write or backup.</summary>
    public bool IsNoOp => !HasContentChanges && Companion is null or { IsNoOp: true };

    internal bool HasContentChanges => OriginalContent is null
        || !string.Equals(OriginalContent, NewContent, System.StringComparison.Ordinal);

    /// <summary>True when the target file does not yet exist.</summary>
    public bool IsNew => OriginalContent is null;
}
