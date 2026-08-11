using LlamaAgent.Core.Configuration;
using LlamaAgent.Infrastructure.Llm;

namespace LlamaAgent.Infrastructure.Tests;

public sealed class LlamaServerClientSettingsScopeTests
{
    [Fact]
    public void Push_UsesClonedTaskSettingsAndRestoresActiveRuntimeSettings()
    {
        var runtime = new LlmSettings
        {
            BaseUrl = "http://127.0.0.1:8081/v1",
            Model = "runtime-model",
            Temperature = 0.3
        };
        using var client = new LlamaServerClient(runtime);
        runtime.Model = "mutated-after-client-created";

        Assert.Equal("runtime-model", client.ActiveSettings.Model);

        var task = new LlmSettings
        {
            BaseUrl = "http://127.0.0.1:8082/v1",
            Model = "task-snapshot-model",
            Temperature = 0.1
        };
        using (client.Push(task))
        {
            task.Model = "mutated-after-scope-created";
            Assert.Equal("task-snapshot-model", client.ActiveSettings.Model);
            Assert.Equal("http://127.0.0.1:8082/v1", client.ActiveSettings.BaseUrl);
            Assert.Equal(0.1, client.ActiveSettings.Temperature);
        }

        Assert.Equal("runtime-model", client.ActiveSettings.Model);
        Assert.Equal("http://127.0.0.1:8081/v1", client.ActiveSettings.BaseUrl);
    }

    [Fact]
    public void Push_NestedScopeRestoresPreviousTaskScope()
    {
        using var client = new LlamaServerClient(new LlmSettings { Model = "runtime" });
        using (client.Push(new LlmSettings { Model = "task-a" }))
        {
            Assert.Equal("task-a", client.ActiveSettings.Model);
            using (client.Push(new LlmSettings { Model = "task-b" }))
            {
                Assert.Equal("task-b", client.ActiveSettings.Model);
            }
            Assert.Equal("task-a", client.ActiveSettings.Model);
        }
        Assert.Equal("runtime", client.ActiveSettings.Model);
    }
}
