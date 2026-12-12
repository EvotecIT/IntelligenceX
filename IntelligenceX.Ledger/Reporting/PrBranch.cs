namespace IntelligenceX.Ledger.Reporting;

// Pushes compare the expected object, including the absent tip of a new branch.
internal sealed class PrBranch(string root, string remote, string reference, string head) {
    private async Task<string> Git(params string[] args) =>
        (await ReporterWorkspaceCache.GitAsync(root, args, default, TimeSpan.FromSeconds(45), nonInteractive: true)
            ?? throw new PrHold("git-" + args[0] + "-unconfirmed")).TrimEnd();

    internal async Task PushAsync(string? previous) {
        if (previous is not null) await Git("merge-base", "--is-ancestor", previous, head);
        await Git("push", "--no-follow-tags", "--force-with-lease=" + reference + ":" + previous,
            remote, head + ":" + reference);
    }

    internal Task DeleteRemoteAsync() =>
        Git("push", "--no-follow-tags", "--force-with-lease=" + reference + ":" + head, remote, ":" + reference);

    internal async Task<string> RetireLocalAsync() {
        var local = await InspectAsync();
        if (local == "absent" && await HasLocalConfigAsync()) return "config-retained";
        if (local != "available") return local;
        // A detached checkout can be rebasing or bisecting this branch. Leave it to Git.
        var registrations = await Git("worktree", "list", "--porcelain", "-z");
        if (registrations.Split('\0').Contains("detached") ||
            await ReporterWorkspaceCache.GitAsync(root, ["merge-base", "--is-ancestor", head, "HEAD"], default,
                TimeSpan.FromSeconds(45), nonInteractive: true) is null)
            return "retained-by-git";
        local = await InspectAsync();
        if (local != "available") return local;
        await Git("update-ref", "--no-deref", "-d", reference, head);
        local = await InspectAsync();
        if (local != "absent") return local;
        if (await HasLocalConfigAsync()) {
            if (await InspectAsync() != "absent") return "changed";
            await Git("config", "--local", "--remove-section", Section);
        }
        return await InspectAsync();
    }

    private string Section => "branch." + reference["refs/heads/".Length..];

    private async Task<bool> HasLocalConfigAsync() {
        var keys = await Git("config", "--local", "--name-only", "--list", "-z");
        return keys.Split('\0').Any(key => key.LastIndexOf('.') == Section.Length &&
            key.StartsWith(Section + ".", StringComparison.Ordinal));
    }

    private async Task<string> InspectAsync() {
        var refs = await Git("for-each-ref", "--format=%(refname)%09%(objectname)%09%(symref)", reference);
        if (refs.Length == 0) return "absent";
        if (refs != reference + "\t" + head) return "changed";
        var registrations = await Git("worktree", "list", "--porcelain", "-z");
        return registrations.Split('\0').Contains("branch " + reference) ? "checked-out" : "available";
    }
}
