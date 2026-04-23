using Microsoft.Build.Locator;

// WHY: MSBuildLocator.RegisterDefaults() MUST run before any Microsoft.Build.* or
// Microsoft.CodeAnalysis.* type is referenced. JIT loads assembly refs on method
// entry, so pushing Roslyn code into a separate method that is invoked AFTER this
// line prevents MSBL001 at runtime. Do NOT inline any Roslyn-touching code here.
MSBuildLocator.RegisterDefaults();

await BlazeDex.Mcp.Bootstrap.RunAsync(args);
