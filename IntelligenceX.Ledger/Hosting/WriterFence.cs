using System.Globalization;
using System.Text;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Optional additional startup gate for supervised recovery. Requires a single, pre-provisioned
/// file on storage with coherent exclusive opens across all writers. Never elect a writer by timeout.</summary>
public sealed record WriterFence(string Id, string PermitPath) {
    internal FileStream Acquire(out long epoch) {
        if (!ValidId(Id) || !Path.IsPathFullyQualified(PermitPath) ||
            File.GetAttributes(PermitPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Invalid writer fence.");
        var handle = new FileStream(PermitPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try {
            if (handle.Length is < 3 or > 256) throw new InvalidDataException("Invalid writer permit size.");
            var bytes = new byte[handle.Length];
            handle.ReadExactly(bytes);
            if (bytes[^1] != '\n' || Encoding.UTF8.GetString(bytes).TrimEnd('\r', '\n').Split(' ') is not [var owner, var generation] ||
                owner != Id || !long.TryParse(generation, NumberStyles.None, CultureInfo.InvariantCulture, out epoch) || epoch < 1)
                throw new InvalidDataException("Writer permit missing or assigned elsewhere.");
            return handle;
        } catch { handle.Dispose(); throw; }
    }

    private static bool ValidId(string id) => CoordinationValidation.Id(id) && id.Length <= 120 && id.All(char.IsAscii);

    internal long Transfer(string target, long expected, bool apply) {
        if (!ValidId(target) || target == Id) throw new InvalidDataException("Select a distinct writer identity.");
        using var handle = Acquire(out var current);
        if (expected != current) throw new InvalidDataException("Writer permit revision changed.");
        var next = checked(current + 1);
        if (apply) {
            // Keep the lock on the original file. A torn transfer must fail closed on restart.
            handle.SetLength(0);
            handle.Position = 0;
            handle.Write(Encoding.UTF8.GetBytes(target + " " + next.ToString(CultureInfo.InvariantCulture) + "\n"));
            handle.Flush(flushToDisk: true);
        }
        return next;
    }
}
