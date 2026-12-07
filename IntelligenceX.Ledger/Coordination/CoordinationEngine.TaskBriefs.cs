using System.Text;
using System.Text.Json;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private const int StandardBriefBytes = 8 * 1024;
    // The writer reads and rewrites the live JSON projection as a unit. Bound the new long briefs in aggregate.
    private const int MaximumLiveLongBriefBytes = 16 * 1024 * 1024;

    private void RequireLongTaskBriefCapacity(string? task) {
        if (!IsLongTaskBrief(task)) return;
        var bytes = JsonEncodedText.Encode(task!).EncodedUtf8Bytes.Length;
        foreach (var work in state.Work.Values) {
            if (!IsLongTaskBrief(work.Request.TaskBrief)) continue;
            bytes += JsonEncodedText.Encode(work.Request.TaskBrief!).EncodedUtf8Bytes.Length;
            Require(bytes <= MaximumLiveLongBriefBytes, "long-task-brief-capacity");
        }
    }

    private static bool IsLongTaskBrief(string? text) => text is not null && Encoding.UTF8.GetByteCount(text) > StandardBriefBytes;
}
