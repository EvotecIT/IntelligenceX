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
        await WithPreparedDeletionAsync(async () => {
            if (await InspectAsync() != "available") throw new PrHold("local-branch-changed");
            if (await HasLocalConfigAsync()) await Git("config", "--local", "--remove-section", Section);
        });
        return await InspectAsync();
    }

    // Prepare locks the exact old tip. A config failure aborts before deletion, so the
    // same plan can retry. If commit fails after removing settings the ref still exists.
    internal async Task WithPreparedDeletionAsync(Func<Task> cleanup) {
        if (reference.Any(char.IsWhiteSpace) || head.Any(char.IsWhiteSpace)) throw new PrHold("invalid-ref");
        var result = await ReporterWorkspaceCache.RunBoundedAsync("git", root,
            ["-C", root, "update-ref", "--no-deref", "--stdin"], default, TimeSpan.FromMinutes(3), true,
            async (git, token) => {
                async Task Command(string command) {
                    await git.StandardInput.WriteAsync((command + "\n").AsMemory(), token);
                    await git.StandardInput.FlushAsync(token);
                    if (await git.StandardOutput.ReadLineAsync(token) != command + ": ok")
                        throw new PrHold("git-transaction-unconfirmed");
                }
                await Command("start");
                await git.StandardInput.WriteAsync($"delete {reference} {head}\n".AsMemory(), token);
                await Command("prepare");
                await cleanup();
                await Command("commit");
            });
        if (result is null) throw new PrHold("git-update-ref-unconfirmed");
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
