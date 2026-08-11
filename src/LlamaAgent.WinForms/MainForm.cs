using System.Diagnostics;
using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Chat;
using LlamaAgent.Application.Configuration;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Startup;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.WinForms;

public sealed class MainForm : Form
{
    private readonly StartupCoordinator _startupCoordinator;
    private readonly ChatCoordinator _chatCoordinator;
    private readonly TaskExecutionCoordinator _taskCoordinator;
    private readonly WinFormsToolPermissionService _permissionService;
    private readonly ILogEventSource _logEventSource;
    private readonly IAppLogger _logger;
    private readonly ISemanticMemoryStore _memoryStore;
    private readonly PromptCatalog _promptCatalog;
    private readonly ILlmServerPropertiesService _llmPropertiesService;
    private readonly LlamaAgentSettings _settings;
    private readonly LlamaAgentSettings _editableSettings;
    private string? _serverModelName;
    private string? _taskSnapshotModel;
    private readonly Label _modelStatus = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleRight,
        AutoEllipsis = true
    };
    private readonly Label _llmStatus = CreateStatusLabel("LLM: not checked");
    private readonly Label _mcpStatus = CreateStatusLabel("MCP: not checked");
    private readonly Label _sqliteStatus = CreateStatusLabel("SQLite: not checked");
    private readonly RichTextBox _logOutput = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BackColor = Color.FromArgb(24, 24, 24),
        ForeColor = Color.Gainsboro,
        Font = new Font("Consolas", 9F),
        WordWrap = false
    };
    private readonly List<AppLogEntry> _logEntries = [];
    private readonly ComboBox _logLevelFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly ComboBox _logCategoryFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly ComboBox _logTaskFilter = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 210 };
    private readonly TextBox _logTextFilter = new() { Width = 220, PlaceholderText = "Search log text..." };
    private readonly CheckBox _logPause = new() { Text = "Pause view", AutoSize = true };
    private readonly CheckBox _logAutoScroll = new() { Text = "Auto-scroll", AutoSize = true, Checked = true };
    private readonly Button _logApplyButton = new() { Text = "Apply", AutoSize = true };
    private readonly Button _logClearButton = new() { Text = "Clear view", AutoSize = true };
    private readonly Button _logOpenDirectoryButton = new() { Text = "Open log folder", AutoSize = true };
    private readonly Button _logCopyButton = new() { Text = "Copy selected", AutoSize = true };
    private readonly RichTextBox _chatOutput = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BackColor = Color.White,
        DetectUrls = true
    };
    private readonly TextBox _chatInput = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        PlaceholderText = "Message..."
    };
    private readonly Button _newChatButton = new() { Text = "New session", Dock = DockStyle.Fill };
    private readonly Button _sendChatButton = new() { Text = "Send", Dock = DockStyle.Fill };
    private readonly Button _stopChatButton = new() { Text = "Stop", Dock = DockStyle.Fill, Enabled = false };
    private readonly ListBox _taskList = new() { Dock = DockStyle.Fill, DisplayMember = nameof(TaskListItem.DisplayText) };
    private readonly TextBox _taskTitleInput = new() { Dock = DockStyle.Fill };
    private readonly TextBox _taskGoalInput = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical };
    private readonly TextBox _workspaceInput = new() { Dock = DockStyle.Fill, Text = @"C:\Temp" };
    private readonly Label _currentStepLabel = new() { Dock = DockStyle.Fill, Text = "-", TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _blockReasonLabel = new() { Dock = DockStyle.Fill, Text = "-", TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _planSegmentLabel = new() { AutoSize = true, Text = "Segment: -", Padding = new Padding(0, 7, 12, 0) };
    private readonly Label _planSegmentGoalLabel = new() { AutoSize = true, Text = "Segment goal: -", Padding = new Padding(0, 7, 12, 0) };
    private readonly Label _planFinalSegmentLabel = new() { AutoSize = true, Text = "Final: -", Padding = new Padding(0, 7, 12, 0) };
    private readonly RichTextBox _taskResultOutput = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BackColor = Color.White,
        DetectUrls = true,
        ScrollBars = RichTextBoxScrollBars.Vertical,
        Text = "Task has not produced a result yet."
    };
    private readonly CheckBox _taskResultAutoScroll = new() { Text = "Auto-scroll", AutoSize = true, Checked = true };
    private readonly Button _startTaskButton = new() { Text = "Start", AutoSize = true, MinimumSize = new Size(82, 30) };
    private readonly Button _pauseTaskButton = new() { Text = "Pause", AutoSize = true, MinimumSize = new Size(82, 30), Enabled = false };
    private readonly Button _resumeTaskButton = new() { Text = "Resume", AutoSize = true, MinimumSize = new Size(82, 30), Enabled = false };
    private readonly Button _stopTaskButton = new() { Text = "Stop", AutoSize = true, MinimumSize = new Size(82, 30), Enabled = false };
    private readonly DataGridView _planGrid = CreatePlanGrid();
    private readonly DataGridView _memoryGrid = CreateMemoryGrid();
    private readonly Label _memoryStatusLabel = new()
    {
        Dock = DockStyle.Fill,
        AutoSize = false,
        TextAlign = ContentAlignment.MiddleLeft,
        BackColor = Color.FromArgb(238, 246, 255),
        Padding = new Padding(10, 4, 10, 4),
        Text = "Semantic memory stores durable facts, decisions, constraints, and lessons produced by completed agent steps."
    };
    private readonly ComboBox _memoryScopeFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly ComboBox _memoryCategoryFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
    private readonly TextBox _memorySearch = new() { Width = 240, PlaceholderText = "Search memory..." };
    private readonly CheckBox _memoryIncludeInactive = new() { Text = "Include inactive", AutoSize = true };
    private readonly Button _memoryRefreshButton = new() { Text = "Refresh", AutoSize = true };
    private readonly Button _memorySaveButton = new() { Text = "Save selected", AutoSize = true };
    private readonly Button _memoryDeleteButton = new() { Text = "Delete selected", AutoSize = true };
    private readonly PropertyGrid _settingsGrid = new()
    {
        Dock = DockStyle.Fill,
        HelpVisible = true,
        ToolbarVisible = true,
        PropertySort = PropertySort.Categorized,
        HelpBackColor = Color.FromArgb(248, 248, 248),
        CommandsVisibleIfAvailable = true
    };
    private readonly ListBox _promptList = new() { Dock = DockStyle.Fill };
    private readonly TextBox _promptEditor = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ScrollBars = ScrollBars.Both,
        AcceptsTab = true,
        Font = new Font("Consolas", 9F),
        WordWrap = false
    };
    private readonly Button _saveSettingsButton = new() { Text = "Save settings", AutoSize = true };
    private readonly Button _editMcpServersButton = new() { Text = "Edit MCP servers...", AutoSize = true };
    private readonly Button _savePromptButton = new() { Text = "Save prompt", AutoSize = true };
    private readonly Button _restorePromptButton = new() { Text = "Restore default", AutoSize = true };
    private readonly ToolStripStatusLabel _taskStatus = new("Task: idle");
    private readonly ToolStripStatusLabel _stepStatus = new("Step: -");
    private readonly ToolStripStatusLabel _sessionStatus = new("Session: -");
    private readonly ToolStripStatusLabel _tokenStatus = new("Tokens: 0 / unknown");
    private readonly ToolStripStatusLabel _rolloverStatus = new("Rollover: 90%");
    private CancellationTokenSource? _startupCancellation;
    private CancellationTokenSource? _chatCancellation;
    private ChatThread? _chatThread;
    private string? _activeTaskId;

    public MainForm(
        StartupCoordinator startupCoordinator,
        ChatCoordinator chatCoordinator,
        TaskExecutionCoordinator taskCoordinator,
        WinFormsToolPermissionService permissionService,
        ILogEventSource logEventSource,
        IAppLogger logger,
        ISemanticMemoryStore memoryStore,
        PromptCatalog promptCatalog,
        ILlmServerPropertiesService llmPropertiesService,
        LlamaAgentSettings settings)
    {
        _startupCoordinator = startupCoordinator;
        _chatCoordinator = chatCoordinator;
        _taskCoordinator = taskCoordinator;
        _permissionService = permissionService;
        _logEventSource = logEventSource;
        _logger = logger;
        _memoryStore = memoryStore;
        _promptCatalog = promptCatalog;
        _llmPropertiesService = llmPropertiesService;
        _settings = settings;
        _editableSettings = CloneSettings(settings);
        _settingsGrid.SelectedObject = _editableSettings;
        UpdateModelStatus();
        InitializeLogFilters();

        Text = "LlamaAgent";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1180, 760);
        Size = new Size(1480, 920);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(0),
            Margin = new Padding(0)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        root.Controls.Add(BuildServiceHeader(), 0, 0);
        root.Controls.Add(BuildWorkspace(), 0, 1);
        root.Controls.Add(BuildStatusStrip(), 0, 2);
        Controls.Add(root);

        _permissionService.AttachOwner(this);
        _logEventSource.EntryWritten += LogEntryWritten;
        _taskCoordinator.Updated += TaskCoordinatorUpdated;
        _taskList.SelectedIndexChanged += TaskListSelectedIndexChanged;
        _startTaskButton.Click += StartTaskClicked;
        _pauseTaskButton.Click += PauseTaskClicked;
        _resumeTaskButton.Click += ResumeTaskClicked;
        _stopTaskButton.Click += StopTaskClicked;
        _memoryScopeFilter.Items.AddRange(["All", "Global", "Workspace", "Task"]);
        _memoryCategoryFilter.Items.AddRange(["All", "Fact", "Decision", "Constraint", "UserPreference", "Environment", "Artifact", "Lesson", "FailurePattern", "OpenIssue"]);
        _memoryScopeFilter.SelectedIndex = 0;
        _memoryCategoryFilter.SelectedIndex = 0;
        _memoryScopeFilter.SelectedIndexChanged += async (_, _) => await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
        _memoryCategoryFilter.SelectedIndexChanged += async (_, _) => await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
        _memoryIncludeInactive.CheckedChanged += async (_, _) => await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
        _memoryRefreshButton.Click += async (_, _) => await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
        _memorySaveButton.Click += SaveSelectedMemoryClicked;
        _memoryDeleteButton.Click += DeleteSelectedMemoryClicked;
        _memorySearch.KeyDown += async (_, args) =>
        {
            if (args.KeyCode == Keys.Enter)
            {
                args.SuppressKeyPress = true;
                await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
            }
        };
        foreach (var promptFile in _promptCatalog.ListPromptFiles())
        {
            _promptList.Items.Add(promptFile);
        }
        _promptList.SelectedIndexChanged += PromptListSelectedIndexChanged;
        _settingsGrid.PropertyValueChanged += (_, _) =>
        {
            _settingsGrid.Refresh();
            UpdateModelStatus();
        };
        _saveSettingsButton.Click += SaveSettingsClicked;
        _editMcpServersButton.Click += EditMcpServersClicked;
        _savePromptButton.Click += SavePromptClicked;
        _restorePromptButton.Click += RestorePromptClicked;
        if (_promptList.Items.Count > 0)
        {
            _promptList.SelectedIndex = 0;
        }
        Shown += MainFormShown;
        FormClosing += MainFormClosing;
    }

    private Control BuildServiceHeader()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 5,
            RowCount = 1,
            BackColor = Color.FromArgb(242, 242, 242),
            Padding = new Padding(8, 5, 8, 5)
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 430));

        panel.Controls.Add(new Label
        {
            Text = "LLAMA AGENT",
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        panel.Controls.Add(_llmStatus, 1, 0);
        panel.Controls.Add(_mcpStatus, 2, 0);
        panel.Controls.Add(_sqliteStatus, 3, 0);
        panel.Controls.Add(_modelStatus, 4, 0);
        return panel;
    }

    private Control BuildWorkspace()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(BuildNavigationPanel(), 0, 0);
        layout.Controls.Add(BuildTabs(), 1, 0);
        return layout;
    }

    private Control BuildNavigationPanel()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            Padding = new Padding(8)
        };
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        panel.Controls.Add(new Label
        {
            Text = "Tasks / Chats",
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        panel.Controls.Add(_taskList, 0, 1);
        var newTaskButton = new Button
        {
            Text = "New task",
            Dock = DockStyle.Fill
        };
        newTaskButton.Click += (_, _) => PrepareNewTask();
        panel.Controls.Add(newTaskButton, 0, 2);
        return panel;
    }

    private Control BuildTabs()
    {
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(CreatePage("Chat", BuildChatView()));
        tabs.TabPages.Add(CreatePage("Task", BuildTaskView()));
        tabs.TabPages.Add(CreatePage("Plan", BuildPlanView()));
        tabs.TabPages.Add(CreatePage("Logs", BuildLogsView()));
        tabs.TabPages.Add(CreatePage("Memory", BuildMemoryView()));
        tabs.TabPages.Add(CreatePage("Configuration", BuildConfigurationView()));
        tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (string.Equals(tabs.SelectedTab?.Text, "Memory", StringComparison.Ordinal))
            {
                await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
            }
        };
        return tabs;
    }

    private Control BuildChatView()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(8)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
        layout.Controls.Add(_chatOutput, 0, 0);

        var inputPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4 };
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        inputPanel.Controls.Add(_chatInput, 0, 0);
        inputPanel.Controls.Add(_newChatButton, 1, 0);
        inputPanel.Controls.Add(_sendChatButton, 2, 0);
        inputPanel.Controls.Add(_stopChatButton, 3, 0);
        layout.Controls.Add(inputPanel, 0, 1);

        _newChatButton.Click += NewChatClicked;
        _sendChatButton.Click += SendChatClicked;
        _stopChatButton.Click += (_, _) => _chatCancellation?.Cancel();
        _chatInput.KeyDown += ChatInputKeyDown;
        return layout;
    }

    private Control BuildTaskView()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 7,
            Padding = new Padding(12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));

        layout.Controls.Add(FieldLabel("Task name"), 0, 0);
        layout.Controls.Add(_taskTitleInput, 1, 0);
        layout.Controls.Add(FieldLabel("Goal"), 0, 1);
        layout.Controls.Add(_taskGoalInput, 1, 1);
        layout.Controls.Add(FieldLabel("Workspace"), 0, 2);
        layout.Controls.Add(_workspaceInput, 1, 2);
        layout.Controls.Add(FieldLabel("Current step"), 0, 3);
        layout.Controls.Add(_currentStepLabel, 1, 3);
        layout.Controls.Add(FieldLabel("Block reason"), 0, 4);
        layout.Controls.Add(_blockReasonLabel, 1, 4);
        var taskResultHeader = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false
        };
        taskResultHeader.Controls.Add(FieldLabel("Task result"));
        taskResultHeader.Controls.Add(_taskResultAutoScroll);
        layout.Controls.Add(taskResultHeader, 0, 5);
        layout.Controls.Add(_taskResultOutput, 1, 5);

        var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight };
        commands.Controls.Add(_startTaskButton);
        commands.Controls.Add(_pauseTaskButton);
        commands.Controls.Add(_resumeTaskButton);
        commands.Controls.Add(_stopTaskButton);
        layout.Controls.Add(commands, 0, 6);
        layout.SetColumnSpan(commands, 2);
        _taskResultAutoScroll.CheckedChanged += (_, _) => ScrollTaskResultToEndIfEnabled();
        return layout;
    }

    private Control BuildPlanView()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 2,
            ColumnCount = 1,
            Padding = new Padding(8)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        header.Controls.Add(_planSegmentLabel);
        header.Controls.Add(_planSegmentGoalLabel);
        header.Controls.Add(_planFinalSegmentLabel);
        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(_planGrid, 0, 1);
        return layout;
    }

    private Control BuildLogsView()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            Padding = new Padding(8)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var filters = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        filters.Controls.Add(new Label { Text = "Level", AutoSize = true, Padding = new Padding(0, 8, 0, 0) });
        filters.Controls.Add(_logLevelFilter);
        filters.Controls.Add(new Label { Text = "Category", AutoSize = true, Padding = new Padding(8, 8, 0, 0) });
        filters.Controls.Add(_logCategoryFilter);
        filters.Controls.Add(new Label { Text = "TaskRunId", AutoSize = true, Padding = new Padding(8, 8, 0, 0) });
        filters.Controls.Add(_logTaskFilter);
        filters.Controls.Add(_logTextFilter);
        filters.Controls.Add(_logApplyButton);

        var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        commands.Controls.Add(_logPause);
        commands.Controls.Add(_logAutoScroll);
        commands.Controls.Add(_logClearButton);
        commands.Controls.Add(_logOpenDirectoryButton);
        commands.Controls.Add(_logCopyButton);
        commands.Controls.Add(new Label
        {
            Text = "Clearing the view does not delete .log or .jsonl files.",
            AutoSize = true,
            Padding = new Padding(10, 8, 0, 0)
        });

        layout.Controls.Add(filters, 0, 0);
        layout.Controls.Add(commands, 0, 1);
        layout.Controls.Add(_logOutput, 0, 2);
        return layout;
    }

    private Control BuildMemoryView()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            Padding = new Padding(8)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var filters = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        filters.Controls.Add(new Label { Text = "Scope", AutoSize = true, Padding = new Padding(0, 8, 0, 0) });
        filters.Controls.Add(_memoryScopeFilter);
        filters.Controls.Add(new Label { Text = "Category", AutoSize = true, Padding = new Padding(8, 8, 0, 0) });
        filters.Controls.Add(_memoryCategoryFilter);
        filters.Controls.Add(_memorySearch);
        filters.Controls.Add(_memoryIncludeInactive);
        filters.Controls.Add(_memoryRefreshButton);
        filters.Controls.Add(_memorySaveButton);
        filters.Controls.Add(_memoryDeleteButton);
        layout.Controls.Add(_memoryStatusLabel, 0, 0);
        layout.Controls.Add(filters, 0, 1);
        layout.Controls.Add(_memoryGrid, 0, 2);
        return layout;
    }

    private Control BuildConfigurationView()
    {
        var tabs = new TabControl { Dock = DockStyle.Fill };

        var settingsPage = new TabPage("Settings");
        var settingsLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            Padding = new Padding(8)
        };
        settingsLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
        settingsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        settingsLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var settingsHelp = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(238, 246, 255),
            Padding = new Padding(10, 6, 10, 6),
            Margin = new Padding(0, 0, 0, 6)
        };
        settingsHelp.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "How to edit: expand a section with the arrow on the left, click the value in the right column, and enter a new value. "
                   + "The selected field description appears at the bottom of the grid. Context thresholds can be entered as percentages, for example 72%. "
                   + "Address, process, database, and log fields take effect after restarting the app."
        });
        settingsLayout.Controls.Add(settingsHelp, 0, 0);
        settingsLayout.Controls.Add(_settingsGrid, 0, 1);

        var settingsCommands = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var expandAll = new Button { Text = "Expand all", AutoSize = true };
        var collapseAll = new Button { Text = "Collapse all", AutoSize = true };
        expandAll.Click += (_, _) => _settingsGrid.ExpandAllGridItems();
        collapseAll.Click += (_, _) => _settingsGrid.CollapseAllGridItems();
        settingsCommands.Controls.Add(_saveSettingsButton);
        settingsCommands.Controls.Add(_editMcpServersButton);
        settingsCommands.Controls.Add(expandAll);
        settingsCommands.Controls.Add(collapseAll);
        settingsCommands.Controls.Add(new Label
        {
            Text = "New tasks receive a settings snapshot. Transport changes require a restart.",
            AutoSize = true,
            Padding = new Padding(10, 8, 0, 0)
        });
        settingsLayout.Controls.Add(settingsCommands, 0, 2);
        settingsPage.Controls.Add(settingsLayout);

        var promptsPage = new TabPage("Prompts");
        var promptLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 2,
            ColumnCount = 2,
            Padding = new Padding(8)
        };
        promptLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        promptLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        promptLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        promptLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        promptLayout.Controls.Add(_promptList, 0, 0);
        promptLayout.Controls.Add(_promptEditor, 1, 0);
        var promptCommands = new FlowLayoutPanel { Dock = DockStyle.Fill };
        promptCommands.Controls.Add(_savePromptButton);
        promptCommands.Controls.Add(_restorePromptButton);
        promptLayout.Controls.Add(promptCommands, 1, 1);
        promptsPage.Controls.Add(promptLayout);

        tabs.TabPages.Add(settingsPage);
        tabs.TabPages.Add(promptsPage);
        return tabs;
    }

    private StatusStrip BuildStatusStrip()
    {
        var strip = new StatusStrip { Dock = DockStyle.Fill, SizingGrip = false };
        strip.Items.Add(_taskStatus);
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(_stepStatus);
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(_sessionStatus);
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(_tokenStatus);
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(_rolloverStatus);
        return strip;
    }

    private async void MainFormShown(object? sender, EventArgs e)
    {
        Shown -= MainFormShown;
        _settingsGrid.ExpandAllGridItems();
        _startupCancellation = new CancellationTokenSource();
        try
        {
            _taskStatus.Text = "Task: initializing";
            var snapshot = await _startupCoordinator.InitializeAsync(_startupCancellation.Token).ConfigureAwait(true);
            ApplyStatus(_sqliteStatus, snapshot.Storage.IsReady, $"SQLite: schema {snapshot.Storage.SchemaVersion}");
            ApplyStatus(_llmStatus, snapshot.Llm.IsAvailable, $"LLM: {snapshot.Llm.Status}");
            ApplyStatus(_mcpStatus, snapshot.Mcp.IsAvailable, $"MCP: {snapshot.Mcp.Status}");
            try
            {
                var properties = await _llmPropertiesService.GetPropertiesAsync(_startupCancellation.Token).ConfigureAwait(true);
                _serverModelName = properties.ModelName;
                UpdateModelStatus();
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
            {
                await _logger.WriteAsync(
                    AppLogLevel.Warning,
                    "LLM",
                    $"Could not read the server model name for the UI header: {ex.Message}",
                    ex,
                    _startupCancellation.Token).ConfigureAwait(true);
            }

            var chatSnapshot = await _chatCoordinator.InitializeAsync(_startupCancellation.Token).ConfigureAwait(true);
            _chatThread = chatSnapshot.Thread;
            RenderChatHistory(chatSnapshot.Messages);
            _sessionStatus.Text = $"Session: {chatSnapshot.Thread.SessionId[..Math.Min(16, chatSnapshot.Thread.SessionId.Length)]}";
            await _taskCoordinator.RecoverAtStartupAsync(_startupCancellation.Token).ConfigureAwait(true);
            await RefreshTaskListAsync(_startupCancellation.Token).ConfigureAwait(true);
            await RefreshMemoryAsync(_startupCancellation.Token).ConfigureAwait(true);
            _taskStatus.Text = "Task: idle";
            _rolloverStatus.Text = $"Rollover: {_settings.Context.SessionRolloverThreshold:P0}";
        }
        catch (OperationCanceledException)
        {
            _taskStatus.Text = "Task: startup cancelled";
        }
        catch (Exception ex)
        {
            _taskStatus.Text = "Task: startup failed";
            ApplyStatus(_sqliteStatus, false, "SQLite: failed");
            await _logger.WriteAsync(AppLogLevel.Critical, "HOST", "Startup initialization failed.", ex).ConfigureAwait(true);
            MessageBox.Show(this, ex.ToString(), "LlamaAgent initialization", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void PromptListSelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_promptList.SelectedItem is not string fileName)
        {
            _promptEditor.Clear();
            return;
        }
        try
        {
            _promptEditor.Text = _promptCatalog.Read(fileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Load prompt", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void EditMcpServersClicked(object? sender, EventArgs e)
    {
        using var dialog = new McpServersEditorDialog(_editableSettings.Mcp.Servers);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        _editableSettings.Mcp.Servers = dialog.Servers.ToList();
        _settingsGrid.Refresh();
        _settingsGrid.ExpandAllGridItems();
    }

    private async void SaveSettingsClicked(object? sender, EventArgs e)
    {
        try
        {
            SettingsLoader.Save(AppContext.BaseDirectory, _editableSettings);
            UpdateModelStatus();
            await _logger.WriteAsync(AppLogLevel.Information, "UI", "Configuration saved for the next application start. Active runtime settings were not mutated.").ConfigureAwait(true);
            MessageBox.Show(
                this,
                $"Configuration saved for the next application start.\n\nActive runtime model: {_settings.Llm.Model}\nSaved model: {_editableSettings.Llm.Model}\n\nExisting tasks keep and reactivate their persisted LLM settings snapshot.", 
                "Configuration",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Save configuration", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void SavePromptClicked(object? sender, EventArgs e)
    {
        if (_promptList.SelectedItem is not string fileName)
        {
            return;
        }
        try
        {
            _promptCatalog.Write(fileName, _promptEditor.Text);
            await _logger.WriteAsync(AppLogLevel.Information, "UI", $"Prompt saved: {fileName}").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Save prompt", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void RestorePromptClicked(object? sender, EventArgs e)
    {
        if (_promptList.SelectedItem is not string fileName)
        {
            return;
        }
        if (MessageBox.Show(
                this,
                $"Restore the packaged default for '{fileName}'?",
                "Restore prompt",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }
        try
        {
            _promptEditor.Text = _promptCatalog.RestoreDefault(fileName);
            await _logger.WriteAsync(AppLogLevel.Information, "UI", $"Prompt restored: {fileName}").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Restore prompt", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task RefreshMemoryAsync(CancellationToken cancellationToken)
    {
        var scope = _memoryScopeFilter.SelectedItem as string;
        var category = _memoryCategoryFilter.SelectedItem as string;
        var records = await _memoryStore.SearchAsync(
            string.Equals(scope, "All", StringComparison.Ordinal) ? null : scope,
            string.Equals(category, "All", StringComparison.Ordinal) ? null : category,
            _memorySearch.Text,
            _memoryIncludeInactive.Checked,
            500,
            cancellationToken).ConfigureAwait(true);

        _memoryGrid.Rows.Clear();
        foreach (var record in records)
        {
            _memoryGrid.Rows.Add(
                record.Id,
                record.Scope,
                record.Category,
                record.MemoryKey,
                record.WorkspaceKey ?? string.Empty,
                record.TaskRunId ?? string.Empty,
                FormatMemoryTags(record.TagsJson),
                record.Content,
                record.Importance,
                record.Confidence.ToString("0.00"),
                record.SourceType,
                record.IsPinned,
                record.IsActive,
                record.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        }

        _memorySaveButton.Enabled = records.Count > 0;
        _memoryDeleteButton.Enabled = records.Count > 0;
        _memoryStatusLabel.Text = records.Count == 0
            ? "No saved memories for the selected filters. Memory appears after a step completes and the agent returns durable memoryCandidates."
            : $"Found {records.Count} memories. These are durable facts, decisions, constraints, and lessons; content, importance, active state, and pinned state can be edited.";
    }

    private async void SaveSelectedMemoryClicked(object? sender, EventArgs e)
    {
        if (_memoryGrid.CurrentRow is null || _memoryGrid.CurrentRow.IsNewRow)
        {
            return;
        }
        try
        {
            var id = Convert.ToString(_memoryGrid.CurrentRow.Cells["Id"].Value) ?? string.Empty;
            var content = Convert.ToString(_memoryGrid.CurrentRow.Cells["Content"].Value) ?? string.Empty;
            var importance = Convert.ToInt32(
                _memoryGrid.CurrentRow.Cells["Importance"].Value,
                System.Globalization.CultureInfo.InvariantCulture);
            var pinned = Convert.ToBoolean(
                _memoryGrid.CurrentRow.Cells["Pinned"].Value,
                System.Globalization.CultureInfo.InvariantCulture);
            var active = Convert.ToBoolean(
                _memoryGrid.CurrentRow.Cells["Active"].Value,
                System.Globalization.CultureInfo.InvariantCulture);
            await _memoryStore.UpdateAsync(id, content, importance, pinned, active, CancellationToken.None).ConfigureAwait(true);
            await _logger.WriteAsync(AppLogLevel.Information, "MEMORY", $"Updated memory {id}.").ConfigureAwait(true);
            await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Update memory", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void DeleteSelectedMemoryClicked(object? sender, EventArgs e)
    {
        if (_memoryGrid.CurrentRow is null || _memoryGrid.CurrentRow.IsNewRow)
        {
            return;
        }
        var id = Convert.ToString(_memoryGrid.CurrentRow.Cells["Id"].Value) ?? string.Empty;
        var key = Convert.ToString(_memoryGrid.CurrentRow.Cells["MemoryKey"].Value) ?? id;
        if (MessageBox.Show(
                this,
                $"Permanently delete memory '{key}'?",
                "Delete memory",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }
        try
        {
            await _memoryStore.DeleteAsync(id, CancellationToken.None).ConfigureAwait(true);
            await _logger.WriteAsync(AppLogLevel.Information, "MEMORY", $"Deleted memory {id}.").ConfigureAwait(true);
            await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Delete memory", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void StartTaskClicked(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_taskTitleInput.Text)
            || string.IsNullOrWhiteSpace(_taskGoalInput.Text)
            || string.IsNullOrWhiteSpace(_workspaceInput.Text))
        {
            MessageBox.Show(this, "Task name, goal and workspace are required.", "Task", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SetTaskControlsBusy(true);
        try
        {
            var state = await _taskCoordinator.StartTaskAsync(
                _taskTitleInput.Text,
                _taskGoalInput.Text,
                _workspaceInput.Text,
                CancellationToken.None).ConfigureAwait(true);
            _activeTaskId = state.Task.Id;
            var history = await _taskCoordinator.LoadPlanHistoryAsync(state.Task.Id, CancellationToken.None)
                .ConfigureAwait(true);
            DisplayTaskState(state, history);
            await RefreshTaskListAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await _logger.WriteAsync(AppLogLevel.Error, "UI", "Starting task failed.", ex).ConfigureAwait(true);
            MessageBox.Show(this, ex.Message, "Start task", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetTaskControlsBusy(false);
        }
    }

    private async void PauseTaskClicked(object? sender, EventArgs e)
    {
        if (_activeTaskId is null)
        {
            return;
        }
        try
        {
            await _taskCoordinator.PauseTaskAsync(_activeTaskId, CancellationToken.None).ConfigureAwait(true);
            await ReloadActiveTaskAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Pause task", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ResumeTaskClicked(object? sender, EventArgs e)
    {
        if (_activeTaskId is null)
        {
            return;
        }
        try
        {
            var state = await _taskCoordinator.LoadTaskAsync(_activeTaskId, CancellationToken.None).ConfigureAwait(true)
                ?? throw new InvalidOperationException("The selected task could not be loaded.");
            if (state.Task.Status == TaskRunStatus.PausedNeedsReview)
            {
                var review = await _taskCoordinator.LoadOpenReviewRequestAsync(
                        _activeTaskId,
                        CancellationToken.None)
                    .ConfigureAwait(true)
                    ?? throw new InvalidOperationException("The task is paused for review, but no open review request was found.");
                using var dialog = new TaskReviewDialog(review);
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                await _taskCoordinator.SubmitReviewAndResumeAsync(
                        _activeTaskId,
                        dialog.SelectedAction,
                        dialog.UserMessage,
                        CancellationToken.None)
                    .ConfigureAwait(true);
            }
            else
            {
                await _taskCoordinator.ResumeTaskAsync(_activeTaskId, CancellationToken.None).ConfigureAwait(true);
            }
            await ReloadActiveTaskAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Resume task", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void StopTaskClicked(object? sender, EventArgs e)
    {
        if (_activeTaskId is null)
        {
            return;
        }
        var confirmation = MessageBox.Show(
            this,
            "Cancel the active task? Persisted history and checkpoints will be retained.",
            "Cancel task",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes)
        {
            return;
        }
        try
        {
            await _taskCoordinator.CancelTaskAsync(_activeTaskId, CancellationToken.None).ConfigureAwait(true);
            await ReloadActiveTaskAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Cancel task", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void TaskListSelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_taskList.SelectedItem is not TaskListItem item)
        {
            return;
        }
        _activeTaskId = item.TaskRunId;
        try
        {
            var state = await _taskCoordinator.LoadTaskAsync(item.TaskRunId, CancellationToken.None).ConfigureAwait(true);
            if (state is not null)
            {
                var history = await _taskCoordinator.LoadPlanHistoryAsync(item.TaskRunId, CancellationToken.None)
                    .ConfigureAwait(true);
                DisplayTaskState(state, history);
            }
        }
        catch (Exception ex)
        {
            await _logger.WriteAsync(AppLogLevel.Error, "UI", "Loading task failed.", ex).ConfigureAwait(true);
        }
    }

    private void TaskCoordinatorUpdated(object? sender, TaskExecutionUpdate update)
    {
        if (IsDisposed)
        {
            return;
        }

        async void Apply()
        {
            _activeTaskId = update.TaskRunId;
            if (!_logTaskFilter.Items.Contains(update.TaskRunId))
            {
                _logTaskFilter.Items.Add(update.TaskRunId);
            }
            _taskStatus.Text = $"Task: {update.TaskStatus}";
            if (update.StepId is not null)
            {
                _currentStepLabel.Text = update.Message;
            }
            if (update.TaskStatus == TaskRunStatus.Blocked)
            {
                _blockReasonLabel.Text = update.Message;
            }
            if (update.CurrentInputTokens is int current && update.MaximumInputTokens is int maximum && maximum > 0)
            {
                var usage = current / (double)maximum;
                _tokenStatus.Text = usage > 1
                    ? $"Tokens: {current:N0} / {maximum:N0} (PRZEKROCZONO LIMIT ×{usage:0.0})"
                    : $"Tokens: {current:N0} / {maximum:N0} ({usage:P0})";
                _tokenStatus.ForeColor = usage >= _settings.Context.EmergencyThreshold
                    ? Color.DarkRed
                    : usage >= _settings.Context.SessionRolloverThreshold
                        ? Color.OrangeRed
                        : usage >= _settings.Context.HardCompressionThreshold
                            ? Color.DarkOrange
                            : usage >= _settings.Context.SoftCompressionThreshold
                                ? Color.OliveDrab
                                : SystemColors.ControlText;
            }
            await RefreshTaskListAsync(CancellationToken.None).ConfigureAwait(true);
            // SQLite is the single source of truth. Event payloads may contain a pre-transition
            // state object (for example Blocked immediately before PausedNeedsReview).
            var state = await _taskCoordinator.LoadTaskAsync(update.TaskRunId, CancellationToken.None).ConfigureAwait(true)
                        ?? update.State;
            if (state is not null)
            {
                var history = await _taskCoordinator.LoadPlanHistoryAsync(update.TaskRunId, CancellationToken.None)
                    .ConfigureAwait(true);
                DisplayTaskState(state, history);
            }
            if (update.TaskStatus == TaskRunStatus.Completed)
            {
                await RefreshMemoryAsync(CancellationToken.None).ConfigureAwait(true);
            }
        }

        if (InvokeRequired)
        {
            BeginInvoke((Action)(() => Apply()));
        }
        else
        {
            Apply();
        }
    }

    private async Task RefreshTaskListAsync(CancellationToken cancellationToken)
    {
        var tasks = await _taskCoordinator.ListTasksAsync(cancellationToken).ConfigureAwait(true);
        var selectedId = _activeTaskId;
        _taskList.BeginUpdate();
        try
        {
            _taskList.Items.Clear();
            foreach (var task in tasks)
            {
                _taskList.Items.Add(new TaskListItem(task.Id, $"[{task.Status}] {task.Title}"));
                if (!_logTaskFilter.Items.Contains(task.Id))
                {
                    _logTaskFilter.Items.Add(task.Id);
                }
            }
            if (selectedId is not null)
            {
                for (var index = 0; index < _taskList.Items.Count; index++)
                {
                    if (_taskList.Items[index] is TaskListItem item && item.TaskRunId == selectedId)
                    {
                        _taskList.SelectedIndex = index;
                        break;
                    }
                }
            }
        }
        finally
        {
            _taskList.EndUpdate();
        }
    }

    private async Task ReloadActiveTaskAsync()
    {
        if (_activeTaskId is null)
        {
            return;
        }
        var state = await _taskCoordinator.LoadTaskAsync(_activeTaskId, CancellationToken.None).ConfigureAwait(true);
        if (state is not null)
        {
            var history = await _taskCoordinator.LoadPlanHistoryAsync(_activeTaskId, CancellationToken.None)
                .ConfigureAwait(true);
            DisplayTaskState(state, history);
        }
        await RefreshTaskListAsync(CancellationToken.None).ConfigureAwait(true);
    }

    private void DisplayTaskState(
        ActiveTaskState state,
        IReadOnlyList<PlanSegmentHistory>? history = null)
    {
        _activeTaskId = state.Task.Id;
        _taskTitleInput.Text = state.Task.Title;
        _taskGoalInput.Text = state.Task.OriginalGoal;
        _workspaceInput.Text = state.Task.WorkspacePath;
        _taskStatus.Text = $"Task: {state.Task.Status}";
        _sessionStatus.Text = $"Session: {state.SessionSequence}";
        _planSegmentLabel.Text = $"Segment: {state.Plan.SegmentNumber} / plan v{state.Plan.Version}";
        _planSegmentGoalLabel.Text = $"Segment goal: {state.Plan.SegmentGoal ?? state.Plan.Goal}";
        _planFinalSegmentLabel.Text = $"Final: {(state.Plan.IsFinalSegment ? "Yes" : "No")}";
        var activeStep = state.Steps.FirstOrDefault(step =>
                             step.Status is PlanStepStatus.Running or PlanStepStatus.Ready or PlanStepStatus.Blocked)
                         ?? (state.Task.Status is TaskRunStatus.Running or TaskRunStatus.Planning or TaskRunStatus.Recovering
                             ? state.Steps.FirstOrDefault(step => step.Status == PlanStepStatus.Pending)
                             : null);
        _currentStepLabel.Text = activeStep is null ? "-" : $"{activeStep.Sequence}. {activeStep.Title} [{activeStep.Status}]";
        _stepStatus.Text = activeStep is null
            ? "Step: -"
            : $"Step: {activeStep.Sequence} [{activeStep.Status}]";
        _blockReasonLabel.Text = state.Task.FailureReason ?? activeStep?.LastError ?? "-";
        var effectiveHistory = history is { Count: > 0 }
            ? history
            : [new PlanSegmentHistory(state.Plan, state.Steps)];
        _taskResultOutput.Text = TaskResultFormatter.Format(state, effectiveHistory);
        ScrollTaskResultToEndIfEnabled();

        _planGrid.Rows.Clear();
        foreach (var step in state.Steps)
        {
            _planGrid.Rows.Add(
                step.Sequence,
                step.Status,
                step.Title,
                step.Objective,
                step.AttemptCount,
                step.StartedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty,
                step.FinishedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty,
                step.ResultSummary ?? step.LastError ?? string.Empty);
        }

        var running = state.Task.Status is TaskRunStatus.Running or TaskRunStatus.Planning or TaskRunStatus.Recovering;
        _startTaskButton.Enabled = !running;
        _pauseTaskButton.Enabled = running;
        _resumeTaskButton.Enabled = state.Task.Status is TaskRunStatus.Paused or TaskRunStatus.PausedNeedsReview or TaskRunStatus.Blocked or TaskRunStatus.Failed;
        _stopTaskButton.Enabled = state.Task.Status is not (TaskRunStatus.Completed or TaskRunStatus.Cancelled);
        _ = UpdateTaskSnapshotModelAsync(state.Task.Id);
    }

    private void PrepareNewTask()
    {
        _activeTaskId = null;
        _taskList.ClearSelected();
        _taskTitleInput.Clear();
        _taskGoalInput.Clear();
        _workspaceInput.Text = @"C:\Temp";
        _currentStepLabel.Text = "-";
        _stepStatus.Text = "Step: -";
        _taskSnapshotModel = null;
        UpdateModelStatus();
        _blockReasonLabel.Text = "-";
        _planSegmentLabel.Text = "Segment: -";
        _planSegmentGoalLabel.Text = "Segment goal: -";
        _planFinalSegmentLabel.Text = "Final: -";
        _taskResultOutput.Text = "Task has not produced a result yet.";
        ScrollTaskResultToEndIfEnabled();
        _planGrid.Rows.Clear();
        _taskStatus.Text = "Task: draft";
        _startTaskButton.Enabled = true;
        _pauseTaskButton.Enabled = false;
        _resumeTaskButton.Enabled = false;
        _stopTaskButton.Enabled = false;
        _taskTitleInput.Focus();
    }

    private void SetTaskControlsBusy(bool busy)
    {
        _startTaskButton.Enabled = !busy;
        _pauseTaskButton.Enabled = !busy && _activeTaskId is not null;
        _resumeTaskButton.Enabled = false;
        _stopTaskButton.Enabled = !busy && _activeTaskId is not null;
        UseWaitCursor = busy;
    }

    private async void NewChatClicked(object? sender, EventArgs e)
    {
        if (_chatCancellation is not null)
        {
            MessageBox.Show(
                this,
                "Stop the current response generation first.",
                "New chat session",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (_chatOutput.TextLength > 0
            && MessageBox.Show(
                this,
                "Start a new empty chat session? The previous conversation will remain saved in SQLite.",
                "New chat session",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            _newChatButton.Enabled = false;
            _sendChatButton.Enabled = false;
            var snapshot = await _chatCoordinator.CreateNewSessionAsync(CancellationToken.None).ConfigureAwait(true);
            _chatThread = snapshot.Thread;
            _chatOutput.Clear();
            _chatInput.Clear();
            _sessionStatus.Text = $"Session: {snapshot.Thread.SessionId[..Math.Min(16, snapshot.Thread.SessionId.Length)]}";
            _tokenStatus.Text = "Tokens: nowa sesja";
            _chatInput.Focus();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Nowa sesja czatu", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _newChatButton.Enabled = true;
            _sendChatButton.Enabled = true;
        }
    }

    private async void SendChatClicked(object? sender, EventArgs e)
    {
        if (_chatThread is null || string.IsNullOrWhiteSpace(_chatInput.Text) || _chatCancellation is not null)
        {
            return;
        }

        var text = _chatInput.Text.Trim();
        _chatInput.Clear();
        _newChatButton.Enabled = false;
        _sendChatButton.Enabled = false;
        _stopChatButton.Enabled = true;
        _chatCancellation = new CancellationTokenSource();
        AppendChatMessage("User", text);
        AppendChatPrefix("Assistant");

        try
        {
            var result = await _chatCoordinator.SendAsync(
                _chatThread,
                text,
                AppendAssistantDeltaAsync,
                _chatCancellation.Token).ConfigureAwait(true);
            _chatOutput.AppendText(Environment.NewLine + Environment.NewLine);
            if (result.AssistantMessage.TokenCount is int tokens)
            {
                _tokenStatus.Text = $"Last completion: {tokens} tokens";
            }
        }
        catch (OperationCanceledException)
        {
            _chatOutput.AppendText(Environment.NewLine + "[generation cancelled]" + Environment.NewLine + Environment.NewLine);
        }
        catch (Exception ex)
        {
            _chatOutput.AppendText(Environment.NewLine + $"[error: {ex.Message}]" + Environment.NewLine + Environment.NewLine);
            MessageBox.Show(this, ex.Message, "Chat error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _chatCancellation.Dispose();
            _chatCancellation = null;
            _newChatButton.Enabled = true;
            _sendChatButton.Enabled = true;
            _stopChatButton.Enabled = false;
            _chatInput.Focus();
        }
    }

    private void ChatInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.Enter)
        {
            e.SuppressKeyPress = true;
            SendChatClicked(sender, EventArgs.Empty);
        }
    }

    private Task AppendAssistantDeltaAsync(string delta)
    {
        void Append()
        {
            _chatOutput.AppendText(delta);
            _chatOutput.SelectionStart = _chatOutput.TextLength;
            _chatOutput.ScrollToCaret();
        }

        if (IsDisposed)
        {
            return Task.CompletedTask;
        }
        if (InvokeRequired)
        {
            BeginInvoke((Action)Append);
        }
        else
        {
            Append();
        }
        return Task.CompletedTask;
    }

    private void RenderChatHistory(IReadOnlyList<StoredMessage> messages)
    {
        _chatOutput.Clear();
        foreach (var message in messages)
        {
            var role = message.Role switch
            {
                MessageRole.User => "User",
                MessageRole.Assistant => "Assistant",
                MessageRole.System => "System",
                MessageRole.Tool => "Tool",
                _ => "Internal"
            };
            AppendChatMessage(role, message.Content);
        }
    }

    private void AppendChatMessage(string role, string content)
    {
        AppendChatPrefix(role);
        _chatOutput.AppendText(content + Environment.NewLine + Environment.NewLine);
        _chatOutput.SelectionStart = _chatOutput.TextLength;
        _chatOutput.ScrollToCaret();
    }

    private void AppendChatPrefix(string role)
    {
        using var boldFont = new Font(_chatOutput.Font, FontStyle.Bold);
        _chatOutput.SelectionFont = boldFont;
        _chatOutput.AppendText(role + ": ");
        _chatOutput.SelectionFont = _chatOutput.Font;
    }

    private void InitializeLogFilters()
    {
        _logLevelFilter.Items.Add("All");
        foreach (var level in Enum.GetNames<AppLogLevel>())
        {
            _logLevelFilter.Items.Add(level);
        }
        _logLevelFilter.SelectedIndex = 0;

        _logCategoryFilter.Items.Add("All");
        foreach (var category in new[]
                 {
                     "HOST", "UI", "AGENT", "PLAN", "STEP", "LLM", "MCP", "TOOL",
                     "CONTEXT", "SUMMARY", "MEMORY", "DATABASE", "RECOVERY", "LLAMA-SERVER"
                 })
        {
            _logCategoryFilter.Items.Add(category);
        }
        _logCategoryFilter.SelectedIndex = 0;
        _logTaskFilter.Items.Add("All");
        _logTaskFilter.SelectedIndex = 0;

        _logApplyButton.Click += (_, _) => RenderLogEntries();
        _logLevelFilter.SelectedIndexChanged += (_, _) => RenderLogEntries();
        _logCategoryFilter.SelectedIndexChanged += (_, _) => RenderLogEntries();
        _logTaskFilter.KeyDown += (_, args) =>
        {
            if (args.KeyCode == Keys.Enter)
            {
                args.SuppressKeyPress = true;
                RenderLogEntries();
            }
        };
        _logTextFilter.KeyDown += (_, args) =>
        {
            if (args.KeyCode == Keys.Enter)
            {
                args.SuppressKeyPress = true;
                RenderLogEntries();
            }
        };
        _logPause.CheckedChanged += (_, _) =>
        {
            if (!_logPause.Checked)
            {
                RenderLogEntries();
            }
        };
        _logClearButton.Click += (_, _) =>
        {
            _logEntries.Clear();
            _logOutput.Clear();
        };
        _logCopyButton.Click += (_, _) => CopySelectedLogText();
        _logOpenDirectoryButton.Click += (_, _) => OpenLogDirectory();
    }

    private void RenderLogEntries()
    {
        if (_logPause.Checked || IsDisposed)
        {
            return;
        }

        var shouldScrollToEnd = _logAutoScroll.Checked;
        _logOutput.SuspendLayout();
        try
        {
            _logOutput.Clear();
            foreach (var entry in _logEntries.Where(MatchesLogFilters))
            {
                _logOutput.AppendText(FormatLogEntry(entry));
            }
        }
        finally
        {
            _logOutput.ResumeLayout();
        }
        if (shouldScrollToEnd)
        {
            ScrollLogToEndIfEnabled();
        }
    }

    private bool MatchesLogFilters(AppLogEntry entry)
    {
        var selectedLevel = Convert.ToString(_logLevelFilter.SelectedItem, System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(selectedLevel)
            && !string.Equals(selectedLevel, "All", StringComparison.OrdinalIgnoreCase)
            && (!Enum.TryParse<AppLogLevel>(selectedLevel, out var minimumLevel) || entry.Level < minimumLevel))
        {
            return false;
        }

        var selectedCategory = Convert.ToString(_logCategoryFilter.SelectedItem, System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(selectedCategory)
            && !string.Equals(selectedCategory, "All", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(entry.Category, selectedCategory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var taskFilter = _logTaskFilter.Text.Trim();
        if (taskFilter.Length > 0
            && !string.Equals(taskFilter, "All", StringComparison.OrdinalIgnoreCase)
            && !(entry.TaskRunId?.Contains(taskFilter, StringComparison.OrdinalIgnoreCase) ?? false)
            && !entry.Message.Contains(taskFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var textFilter = _logTextFilter.Text.Trim();
        return textFilter.Length == 0
               || entry.Message.Contains(textFilter, StringComparison.OrdinalIgnoreCase)
               || entry.Category.Contains(textFilter, StringComparison.OrdinalIgnoreCase)
               || (entry.Exception?.ToString().Contains(textFilter, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string FormatLogEntry(AppLogEntry entry)
    {
        var correlation = new[]
            {
                entry.TaskRunId is null ? null : $"task={entry.TaskRunId}",
                entry.SessionId is null ? null : $"session={entry.SessionId}",
                entry.TurnId is null ? null : $"turn={entry.TurnId}",
                entry.StepId is null ? null : $"step={entry.StepId}",
                entry.ToolCallId is null ? null : $"tool={entry.ToolCallId}"
            }
            .Where(value => value is not null)
            .ToArray();
        var suffix = correlation.Length == 0 ? string.Empty : " [" + string.Join(", ", correlation) + "]";
        var exception = entry.Exception is null ? string.Empty : Environment.NewLine + entry.Exception;
        return $"[{entry.Timestamp:HH:mm:ss.fff}] [{entry.Level}] [{entry.Category}]{suffix} {entry.Message}{exception}{Environment.NewLine}";
    }

    private void ScrollLogToEndIfEnabled()
    {
        if (!_logAutoScroll.Checked)
        {
            return;
        }
        ScrollRichTextBoxToEnd(_logOutput);
    }

    private void ScrollTaskResultToEndIfEnabled()
    {
        if (!_taskResultAutoScroll.Checked)
        {
            return;
        }
        ScrollRichTextBoxToEnd(_taskResultOutput);
    }

    private static void ScrollRichTextBoxToEnd(RichTextBox box)
    {
        if (box.IsDisposed || !box.IsHandleCreated)
        {
            return;
        }
        box.SelectionStart = box.TextLength;
        box.SelectionLength = 0;
        box.ScrollToCaret();
    }

    private void CopySelectedLogText()
    {
        var text = string.IsNullOrEmpty(_logOutput.SelectedText)
            ? _logOutput.Text
            : _logOutput.SelectedText;
        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
        }
    }

    private void OpenLogDirectory()
    {
        var directory = SettingsLoader.ResolvePath(AppContext.BaseDirectory, _settings.Logging.LogDirectory);
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{directory}\"",
            UseShellExecute = true
        });
    }

    private void LogEntryWritten(object? sender, AppLogEntry entry)
    {
        if (IsDisposed)
        {
            return;
        }

        void Append()
        {
            _logEntries.Add(entry);
            if (entry.TaskRunId is { Length: > 0 }
                && !_logTaskFilter.Items.Contains(entry.TaskRunId))
            {
                _logTaskFilter.Items.Add(entry.TaskRunId);
            }
            if (!_logCategoryFilter.Items.Contains(entry.Category))
            {
                _logCategoryFilter.Items.Add(entry.Category);
            }
            if (!_logPause.Checked && MatchesLogFilters(entry))
            {
                _logOutput.AppendText(FormatLogEntry(entry));
                ScrollLogToEndIfEnabled();
            }
        }

        if (InvokeRequired)
        {
            BeginInvoke((Action)Append);
        }
        else
        {
            Append();
        }
    }

    private void MainFormClosing(object? sender, FormClosingEventArgs e)
    {
        _startupCancellation?.Cancel();
        _startupCancellation?.Dispose();
        _chatCancellation?.Cancel();
        _chatCancellation?.Dispose();
        _taskCoordinator.Updated -= TaskCoordinatorUpdated;
        _logEventSource.EntryWritten -= LogEntryWritten;
    }

    private Button CreateCommandButton(string text, string logMessage)
    {
        var button = new Button { Text = text, AutoSize = true, MinimumSize = new Size(82, 30) };
        button.Click += async (_, _) =>
            await _logger.WriteAsync(AppLogLevel.Information, "UI", logMessage).ConfigureAwait(true);
        return button;
    }

    private async Task UpdateTaskSnapshotModelAsync(string taskRunId)
    {
        try
        {
            var snapshot = await _taskCoordinator.LoadTaskSettingsSnapshotAsync(
                    taskRunId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            if (!string.Equals(_activeTaskId, taskRunId, StringComparison.Ordinal))
            {
                return;
            }
            _taskSnapshotModel = snapshot?.Llm.Model;
            UpdateModelStatus();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            await _logger.WriteAsync(
                AppLogLevel.Warning,
                "UI",
                $"Could not display settings snapshot for task {taskRunId}: {ex.Message}",
                ex).ConfigureAwait(true);
        }
    }

    private void UpdateModelStatus()
    {
        var parts = new List<string>
        {
            $"Runtime: {_settings.Llm.Model}",
            $"Server: {_serverModelName ?? "unknown"}"
        };
        if (!string.IsNullOrWhiteSpace(_taskSnapshotModel))
        {
            parts.Add($"Task: {_taskSnapshotModel}");
        }
        if (!string.Equals(_editableSettings.Llm.Model, _settings.Llm.Model, StringComparison.Ordinal))
        {
            parts.Add($"After restart: {_editableSettings.Llm.Model}");
        }
        _modelStatus.Text = string.Join(" | ", parts);
        _modelStatus.ForeColor = !string.IsNullOrWhiteSpace(_serverModelName)
                                 && !string.Equals(_serverModelName, _settings.Llm.Model, StringComparison.OrdinalIgnoreCase)
            ? Color.DarkOrange
            : !string.Equals(_editableSettings.Llm.Model, _settings.Llm.Model, StringComparison.Ordinal)
                ? Color.DarkOrange
                : SystemColors.ControlText;
    }

    private static LlamaAgentSettings CloneSettings(LlamaAgentSettings settings)
        => JsonSerializer.Deserialize<LlamaAgentSettings>(
               JsonSerializer.Serialize(settings, AgentJson.Options),
               AgentJson.Options)
           ?? throw new InvalidDataException("Could not create editable settings copy.");

    private static DataGridView CreatePlanGrid()
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false
        };
        grid.Columns.Add("Sequence", "No.");
        grid.Columns.Add("Status", "Status");
        grid.Columns.Add("Title", "Title");
        grid.Columns.Add("Objective", "Objective");
        grid.Columns.Add("Attempt", "Attempt");
        grid.Columns.Add("Started", "Started");
        grid.Columns.Add("Finished", "Finished");
        grid.Columns.Add("Result", "Result");
        return grid;
    }

    private static string FormatMemoryTags(string tagsJson)
    {
        try
        {
            var tags = JsonSerializer.Deserialize<string[]>(tagsJson) ?? [];
            return string.Join(", ", tags.Where(tag => !string.IsNullOrWhiteSpace(tag)));
        }
        catch (JsonException)
        {
            return tagsJson;
        }
    }

    private static DataGridView CreateMemoryGrid()
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = false,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false
        };
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Id", HeaderText = "Id", Visible = false, ReadOnly = true });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Scope", HeaderText = "Scope", ReadOnly = true, Width = 80 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Category", HeaderText = "Category", ReadOnly = true, Width = 100 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "MemoryKey", HeaderText = "Memory key", ReadOnly = true, Width = 180 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Workspace", HeaderText = "Workspace", ReadOnly = true, Width = 220 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "TaskRunId", HeaderText = "Task", ReadOnly = true, Width = 240 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Tags", HeaderText = "Tags", ReadOnly = true, Width = 140 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Content", HeaderText = "Content", ReadOnly = false, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 260 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Importance", HeaderText = "Importance", ReadOnly = false, Width = 80 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Confidence", HeaderText = "Confidence", ReadOnly = true, Width = 80 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Source", HeaderText = "Source", ReadOnly = true, Width = 90 });
        grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Pinned", HeaderText = "Pinned", ReadOnly = false, Width = 60 });
        grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Active", HeaderText = "Active", ReadOnly = false, Width = 60 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Updated", HeaderText = "Updated", ReadOnly = true, Width = 145 });
        return grid;
    }

    private static Label CreateStatusLabel(string text)
        => new()
        {
            Text = text,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };

    private static Label FieldLabel(string text)
        => new() { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };

    private static TabPage CreatePage(string title, Control content)
    {
        var page = new TabPage(title);
        page.Controls.Add(content);
        return page;
    }

    private static void ApplyStatus(Label label, bool healthy, string text)
    {
        label.Text = text;
        label.ForeColor = healthy ? Color.DarkGreen : Color.DarkRed;
    }


    private sealed record TaskListItem(string TaskRunId, string DisplayText);
}
