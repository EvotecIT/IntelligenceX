using IntelligenceX.Ledger.Hosting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class WriterFenceTests {
    [Fact]
    public void TransferRequiresStoppedOwnerAndExactEpochAndExcludesPreviousOwner() {
        var root = LedgerTestPaths.NewDirectory("permit");
        Directory.CreateDirectory(root);
        try {
            var file = Path.Combine(root, "permit");
            var first = new WriterFence("writer-a", file);
            var second = new WriterFence("writer-b", file);
            Assert.Throws<FileNotFoundException>(() => first.Acquire(out _));
            File.WriteAllText(file, "writer-a 1\n");
            using (first.Acquire(out var epoch)) {
                Assert.Equal(1, epoch);
                Assert.Throws<IOException>(() => first.Transfer("writer-b", 1, true));
                Assert.Throws<IOException>(() => second.Acquire(out _));
            }
            Assert.Equal(2, first.Transfer("writer-b", 1, false));
            Assert.Throws<InvalidDataException>(() => second.Acquire(out _));
            Assert.Equal(2, first.Transfer("writer-b", 1, true));
            Assert.Throws<InvalidDataException>(() => first.Acquire(out _));
            Assert.Throws<InvalidDataException>(() => second.Transfer("writer-a", 1, true));
            using (second.Acquire(out var next)) Assert.Equal(2, next);
            File.WriteAllText(file, "writer-b ");
            Assert.Throws<InvalidDataException>(() => second.Acquire(out _));
        } finally { Directory.Delete(root, true); }
    }
}
