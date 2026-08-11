using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.WinForms;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class ToolPermissionSettingsTests
{
    [Fact]
    public async Task AllowAll_AutomaticallyAllowsWriteCapableTool()
    {
        var settings = CreateSettings(McpWritePermissionMode.AllowAll);
        var service = new WinFormsToolPermissionService(settings);

        var decision = await service.RequestAsync(CreateRequest("local__write_text_file"), CancellationToken.None);

        Assert.Equal(ToolPermissionDecision.AllowForTask, decision);
    }

    [Fact]
    public async Task DenyAll_AutomaticallyDeniesWriteCapableTool()
    {
        var settings = CreateSettings(McpWritePermissionMode.DenyAll);
        var service = new WinFormsToolPermissionService(settings);

        var decision = await service.RequestAsync(CreateRequest("local__write_text_file"), CancellationToken.None);

        Assert.Equal(ToolPermissionDecision.Deny, decision);
    }

    [Fact]
    public async Task AskMode_AutoAllowedPatternSuppressesDialog()
    {
        var settings = CreateSettings(McpWritePermissionMode.Ask);
        settings.Agent.AutoAllowedMcpTools = "local__list_directory;local__read_*";
        var service = new WinFormsToolPermissionService(settings);

        var exactDecision = await service.RequestAsync(CreateRequest("local__list_directory"), CancellationToken.None);
        var wildcardDecision = await service.RequestAsync(CreateRequest("local__read_text_file"), CancellationToken.None);

        Assert.Equal(ToolPermissionDecision.AllowForTask, exactDecision);
        Assert.Equal(ToolPermissionDecision.AllowForTask, wildcardDecision);
    }

    [Fact]
    public async Task WorkspaceSafe_AutomaticallyAllowsLocalWriteInsideWorkspace()
    {
        var settings = CreateSettings(McpWritePermissionMode.WorkspaceSafe);
        var service = new WinFormsToolPermissionService(settings);
        var descriptor = CreateDescriptor("local__write_text_file") with
        {
            Capabilities = ["filesystem.write"],
            SideEffect = McpToolSideEffect.LocalWrite
        };
        var request = new ToolPermissionRequest(
            "task-1",
            "step-1",
            descriptor,
            "{\"path\":\"C:\\\\Work\\\\App\\\\Program.cs\"}",
            @"C:\Work\App");

        var decision = await service.RequestAsync(request, CancellationToken.None);

        Assert.Equal(ToolPermissionDecision.AllowForTask, decision);
    }

    [Fact]
    public async Task WorkspaceSafe_DoesNotAutoAllowPathOutsideWorkspace()
    {
        var settings = CreateSettings(McpWritePermissionMode.WorkspaceSafe);
        var service = new WinFormsToolPermissionService(settings);
        var descriptor = CreateDescriptor("local__write_text_file") with
        {
            Capabilities = ["filesystem.write"],
            SideEffect = McpToolSideEffect.LocalWrite
        };
        var request = new ToolPermissionRequest(
            "task-1",
            "step-1",
            descriptor,
            "{\"path\":\"C:\\\\Other\\\\Program.cs\"}",
            @"C:\Work\App");

        var decision = await service.RequestAsync(request, CancellationToken.None);

        Assert.Equal(ToolPermissionDecision.Deny, decision);
    }

    [Fact]
    public void WorkspacePolicy_RejectsDestructiveAndGenericShellCapabilities()
    {
        var destructive = CreateDescriptor("local__delete_path") with
        {
            Capabilities = ["filesystem.delete"],
            SideEffect = McpToolSideEffect.Destructive
        };
        var shell = CreateDescriptor("local__run_power_shell") with
        {
            Capabilities = ["command.execute"],
            SideEffect = McpToolSideEffect.Unknown
        };

        var destructiveResult = WorkspaceToolPermissionPolicy.Evaluate(new ToolPermissionRequest(
            "task-1",
            "step-1",
            destructive,
            "{\"path\":\"C:\\\\Work\\\\App\\\\bin\"}",
            @"C:\Work\App"));
        var shellResult = WorkspaceToolPermissionPolicy.Evaluate(new ToolPermissionRequest(
            "task-1",
            "step-1",
            shell,
            "{\"command\":\"dotnet build C:\\\\Work\\\\App\\\\App.csproj\"}",
            @"C:\Work\App"));

        Assert.False(destructiveResult.AutoAllow);
        Assert.False(shellResult.AutoAllow);
    }

    [Fact]
    public async Task ReadOnlyTool_IsAllowedEvenWhenWriteToolsAreDenied()
    {
        var settings = CreateSettings(McpWritePermissionMode.DenyAll);
        var service = new WinFormsToolPermissionService(settings);
        var descriptor = CreateDescriptor("local__server_info") with { IsReadOnly = true };
        var request = new ToolPermissionRequest("task-1", "step-1", descriptor, "{}");

        var decision = await service.RequestAsync(request, CancellationToken.None);

        Assert.Equal(ToolPermissionDecision.AllowOnce, decision);
    }

    private static LlamaAgentSettings CreateSettings(McpWritePermissionMode mode)
        => new()
        {
            Agent = new AgentRuntimeSettings
            {
                McpWritePermissionMode = mode
            }
        };

    private static ToolPermissionRequest CreateRequest(string stableName)
        => new("task-1", "step-1", CreateDescriptor(stableName), "{}");

    private static McpToolDescriptor CreateDescriptor(string stableName)
        => new(
            "local",
            stableName[(stableName.IndexOf("__", StringComparison.Ordinal) + 2)..],
            stableName,
            "test tool",
            "{\"type\":\"object\"}",
            false,
            false);
}
