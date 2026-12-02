using System.Text;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Hook;

/// <summary>Claude Code session hook for the Ledger inbox, published as Native AOT so it starts in milliseconds.
/// Usage: IntelligenceX.Ledger.Hook inbox --config &lt;agent.json&gt;, with the hook payload on stdin.</summary>
public static class Program {
    public static async Task<int> Main(string[] args) {
        if (args.Length != 3 || args[0] != "inbox" || args[1] != "--config") {
            Console.Error.WriteLine("Usage: IntelligenceX.Ledger.Hook inbox --config <agent-json-file>");
            // Claude reserves exit code 2 for an asyncRewake event.
            return 1;
        }
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;
        return await LedgerInbox.RunAsync(args[2], Console.In, Console.Out);
    }
}
