# Analysis Command Matrix

## Fast
- `dotnet run --project IntelligenceX.Cli/IntelligenceX.Cli.csproj --framework net10.0 -- analyze validate-catalog --workspace .`
- `dotnet run --project IntelligenceX.Cli/IntelligenceX.Cli.csproj --framework net10.0 -- analyze run --config .intelligencex/reviewer.json --out artifacts --framework net10.0`

## Full
- Fast commands +
- `dotnet build IntelligenceX.sln -c Release`
- `dotnet test IntelligenceX.sln -c Release`
- `dotnet ./IntelligenceX.Tests/bin/Release/net10.0/IntelligenceX.Tests.dll`
