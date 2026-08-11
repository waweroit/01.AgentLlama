using System.ComponentModel;
using LlamaAgent.Core.Configuration;

namespace LlamaAgent.WinForms;

internal sealed class McpServersEditorDialog : Form
{
    private readonly BindingList<McpServerSettings> _servers;
    private readonly DataGridView _serverGrid = new()
    {
        Dock = DockStyle.Fill,
        AutoGenerateColumns = false,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToOrderColumns = false,
        MultiSelect = false,
        ReadOnly = true,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None
    };
    private readonly PropertyGrid _detailsGrid = new()
    {
        Dock = DockStyle.Fill,
        HelpVisible = true,
        ToolbarVisible = true,
        PropertySort = PropertySort.Categorized,
        HelpBackColor = Color.FromArgb(248, 248, 248)
    };

    public McpServersEditorDialog(IEnumerable<McpServerSettings> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _servers = new BindingList<McpServerSettings>(source.Select(Clone).ToList());

        Text = "MCP Servers";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(980, 620);
        Size = new Size(1180, 720);
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.Sizable;

        ConfigureGrid();
        Controls.Add(BuildLayout());

        _serverGrid.DataSource = _servers;
        _serverGrid.SelectionChanged += (_, _) => ShowSelectedServer();
        _detailsGrid.PropertyValueChanged += (_, _) =>
        {
            _serverGrid.Refresh();
            _detailsGrid.Refresh();
        };

        Shown += (_, _) =>
        {
            if (_serverGrid.Rows.Count > 0)
            {
                _serverGrid.Rows[0].Selected = true;
                _serverGrid.CurrentCell = _serverGrid.Rows[0].Cells[0];
            }
            ShowSelectedServer();
        };
    }

    public IReadOnlyList<McpServerSettings> Servers => _servers.Select(Clone).ToArray();

    private Control BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));

        root.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(238, 246, 255),
            Padding = new Padding(10, 6, 10, 6),
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "Select a server in the table, then edit its properties on the right. "
                   + "The selected field description is shown at the bottom of the details panel. "
                   + "MCP connection changes take effect after saving settings and restarting the app."
        }, 0, 0);

        var editor = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 8, 0, 8)
        };
        editor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43));
        editor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57));
        editor.Controls.Add(_serverGrid, 0, 0);
        editor.Controls.Add(_detailsGrid, 1, 0);
        root.Controls.Add(editor, 0, 1);

        var commands = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1
        };
        commands.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        commands.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var leftCommands = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var addButton = new Button { Text = "Add server", AutoSize = true };
        var removeButton = new Button { Text = "Remove selected", AutoSize = true };
        addButton.Click += (_, _) => AddServer();
        removeButton.Click += (_, _) => RemoveSelectedServer();
        leftCommands.Controls.Add(addButton);
        leftCommands.Controls.Add(removeButton);
        commands.Controls.Add(leftCommands, 0, 0);

        var rightCommands = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        var okButton = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(90, 30) };
        var cancelButton = new Button { Text = "Cancel", AutoSize = true, MinimumSize = new Size(90, 30), DialogResult = DialogResult.Cancel };
        okButton.Click += (_, _) => AcceptChanges();
        rightCommands.Controls.Add(okButton);
        rightCommands.Controls.Add(cancelButton);
        commands.Controls.Add(rightCommands, 1, 0);

        AcceptButton = okButton;
        CancelButton = cancelButton;
        root.Controls.Add(commands, 0, 2);
        return root;
    }

    private void ConfigureGrid()
    {
        _serverGrid.Columns.Add(new DataGridViewCheckBoxColumn
        {
            DataPropertyName = nameof(McpServerSettings.Enabled),
            HeaderText = "Enabled",
            Width = 65
        });
        _serverGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            DataPropertyName = nameof(McpServerSettings.Name),
            HeaderText = "Name",
            Width = 120
        });
        _serverGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            DataPropertyName = nameof(McpServerSettings.BaseUrl),
            HeaderText = "MCP URL",
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
        });
    }

    private void AddServer()
    {
        var server = new McpServerSettings
        {
            Name = GenerateUniqueName(),
            BaseUrl = "http://127.0.0.1:5056/mcp",
            Enabled = true
        };
        _servers.Add(server);
        var rowIndex = _servers.Count - 1;
        _serverGrid.ClearSelection();
        _serverGrid.Rows[rowIndex].Selected = true;
        _serverGrid.CurrentCell = _serverGrid.Rows[rowIndex].Cells[0];
        ShowSelectedServer();
        _detailsGrid.Focus();
    }

    private void RemoveSelectedServer()
    {
        if (_serverGrid.CurrentRow?.DataBoundItem is not McpServerSettings server)
        {
            return;
        }
        if (MessageBox.Show(
                this,
                $"Remove MCP server '{server.Name}'?",
                "MCP Servers",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        _servers.Remove(server);
        ShowSelectedServer();
    }

    private void ShowSelectedServer()
    {
        _detailsGrid.SelectedObject = _serverGrid.CurrentRow?.DataBoundItem;
        if (_detailsGrid.SelectedObject is not null)
        {
            _detailsGrid.ExpandAllGridItems();
        }
    }

    private void AcceptChanges()
    {
        _serverGrid.EndEdit();
        _detailsGrid.Refresh();

        var normalizedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in _servers)
        {
            if (string.IsNullOrWhiteSpace(server.Name))
            {
                ShowValidationError("Every server must have a non-empty name.");
                return;
            }
            var normalizedName = new string(server.Name
                .Select(character => char.IsLetterOrDigit(character) || character == '_' ? character : '_')
                .ToArray());
            if (!normalizedNames.Add(normalizedName))
            {
                ShowValidationError($"Name '{server.Name}' collides with another server after normalization.");
                return;
            }
            if (!Uri.TryCreate(server.BaseUrl, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https"))
            {
                ShowValidationError($"Server '{server.Name}' has an invalid HTTP/HTTPS URL.");
                return;
            }
            if (server.RequestTimeoutSeconds < 1)
            {
                ShowValidationError($"Server '{server.Name}' timeout must be greater than 0 seconds.");
                return;
            }
            if (server.ReconnectMaxAttempts < 1
                || server.ReconnectInitialDelayMilliseconds < 50
                || server.ReconnectMaxDelayMilliseconds < server.ReconnectInitialDelayMilliseconds)
            {
                ShowValidationError(
                    $"Server '{server.Name}' reconnect settings are invalid. "
                    + "Attempts >= 1, initial delay >= 50 ms, max delay >= initial delay.");
                return;
            }
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private void ShowValidationError(string message)
        => MessageBox.Show(this, message, "Invalid MCP settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private string GenerateUniqueName()
    {
        const string prefix = "server";
        var index = 1;
        while (_servers.Any(server => string.Equals(server.Name, prefix + index, StringComparison.OrdinalIgnoreCase)))
        {
            index++;
        }
        return prefix + index;
    }

    private static McpServerSettings Clone(McpServerSettings source)
        => new()
        {
            Name = source.Name,
            BaseUrl = source.BaseUrl,
            ApiKey = source.ApiKey,
            Enabled = source.Enabled,
            RequestTimeoutSeconds = source.RequestTimeoutSeconds,
            ReconnectMaxAttempts = source.ReconnectMaxAttempts,
            ReconnectInitialDelayMilliseconds = source.ReconnectInitialDelayMilliseconds,
            ReconnectMaxDelayMilliseconds = source.ReconnectMaxDelayMilliseconds
        };
}
