using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>One persistent private key per native session. Never overwrite, repair or rotate an existing key.</summary>
internal static class DiscussionKeyStore {
    private const UnixFileMode FileModeBits = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryModeBits = FileModeBits | UnixFileMode.UserExecute;

    internal static string DirectoryFor(string configPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "discussion-keys");

    /// <summary>Check an existing session without enrolling a key or creating a directory.</summary>
    internal static bool Matches(string directory, string provider, Guid session, string publicKey) {
        if (provider is not ("codex" or "claude") || session == Guid.Empty) return false;
        try {
            RequirePrivate(new DirectoryInfo(directory));
            using var key = Read(Path.Combine(directory, $"{provider}-{session:D}.p8"));
            return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) == publicKey;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException) {
            return false;
        }
    }

    internal static ECDsa Open(string directory, string provider, Guid session) {
        if (provider is not ("codex" or "claude") || session == Guid.Empty) throw new InvalidOperationException();
        var root = new DirectoryInfo(directory);
        if (OperatingSystem.IsWindows()) CreateWindowsDirectory(root);
        else Directory.CreateDirectory(root.FullName, DirectoryModeBits);
        RequirePrivate(root);
        var path = Path.Combine(root.FullName, $"{provider}-{session:D}.p8");
        if (!File.Exists(path)) Publish(path);
        return Read(path);
    }

    private static ECDsa Read(string path) {
        RequirePrivate(new FileInfo(path));
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 1024) throw new CryptographicException("Invalid discussion key size.");
        var bytes = new byte[stream.Length];
        var key = ECDsa.Create();
        try {
            stream.ReadExactly(bytes);
            key.ImportPkcs8PrivateKey(bytes, out var read);
            if (read != bytes.Length) throw new CryptographicException("Invalid discussion key data.");
            return key;
        } catch {
            key.Dispose();
            throw;
        } finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void Publish(string path) {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileModeBits;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try {
            using (var stream = new FileStream(temporary, options)) {
                RequirePrivate(new FileInfo(temporary));
                var bytes = key.ExportPkcs8PrivateKey();
                try { stream.Write(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { } // Another MCP process published first. Load its key.
        } finally { File.Delete(temporary); }
    }

    private static void RequirePrivate(FileSystemInfo item) {
        item.Refresh();
        if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Expected a local discussion key path without links.");
        if (OperatingSystem.IsWindows()) {
            using var current = WindowsIdentity.GetCurrent();
            FileSystemSecurity acl = item is DirectoryInfo root ? root.GetAccessControl() : ((FileInfo)item).GetAccessControl();
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
            var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (current.User is { } user && owner is not null && (owner.Equals(user) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)) &&
                rules.Count == 1 && rules[0] is FileSystemAccessRule rule && rule.AccessControlType == AccessControlType.Allow &&
                rule.IdentityReference.Equals(current.User)) return;
        } else if (File.GetUnixFileMode(item.FullName) == (item is DirectoryInfo ? DirectoryModeBits : FileModeBits)) {
            return;
        }
        throw new UnauthorizedAccessException("Discussion key permissions must be private.");
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsDirectory(DirectoryInfo root) {
        if (root.Exists) return;
        using var current = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetOwner(current.User!);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(current.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        root.Create(security);
    }
}
