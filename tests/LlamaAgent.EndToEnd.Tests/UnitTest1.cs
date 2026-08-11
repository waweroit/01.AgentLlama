using LlamaAgent.WinForms;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class ReleaseArtifactTests
{
    [Fact]
    public void WinFormsAssembly_UsesRequiredExecutableName()
    {
        var assemblyName = typeof(MainForm).Assembly.GetName().Name;
        Assert.Equal("llama-agent", assemblyName);
    }
}
