using LlamaAgent.Core.Domain;

namespace LlamaAgent.WinForms;

public sealed class TaskReviewDialog : Form
{
    private readonly TaskReviewRequest _request;
    private readonly ComboBox _actionBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TextBox _guidanceBox = new()
    {
        Multiline = true,
        AcceptsReturn = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill
    };
    private readonly Label _guidanceLabel = new()
    {
        Text = "Guidance for the agent",
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.BottomLeft
    };

    public TaskReviewDialog(TaskReviewRequest request)
    {
        _request = request;
        Text = "Task review required";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(720, 500);
        Size = new Size(820, 620);
        ShowIcon = false;
        ShowInTaskbar = false;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 7,
            Padding = new Padding(12)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));

        layout.Controls.Add(new Label
        {
            Text = $"Reason: {request.ReasonCode}",
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        layout.Controls.Add(new TextBox
        {
            Text = request.Summary,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill
        }, 0, 1);
        layout.Controls.Add(new Label
        {
            Text = $"Recommended action: {DisplayAction(request.RecommendedAction)}",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 2);
        layout.Controls.Add(_actionBox, 0, 3);
        layout.Controls.Add(_guidanceLabel, 0, 4);
        layout.Controls.Add(_guidanceBox, 0, 5);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 6, 0, 0)
        };
        var cancel = new Button { Text = "Close", DialogResult = DialogResult.Cancel, AutoSize = true };
        var apply = new Button { Text = "Apply", AutoSize = true };
        apply.Click += ApplyClicked;
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(apply);
        layout.Controls.Add(buttons, 0, 6);

        Controls.Add(layout);
        AcceptButton = apply;
        CancelButton = cancel;

        foreach (var action in request.AvailableActions)
        {
            _actionBox.Items.Add(new ReviewActionItem(action, DisplayAction(action)));
        }
        var recommended = _actionBox.Items
            .Cast<ReviewActionItem>()
            .FirstOrDefault(item => item.Action == request.RecommendedAction);
        _actionBox.SelectedItem = recommended ?? _actionBox.Items.Cast<object>().FirstOrDefault();
        _actionBox.SelectedIndexChanged += (_, _) => UpdateGuidanceRequirement();
        UpdateGuidanceRequirement();
    }

    public TaskReviewAction SelectedAction
        => (_actionBox.SelectedItem as ReviewActionItem)?.Action
           ?? _request.RecommendedAction;

    public string UserMessage => _guidanceBox.Text.Trim();

    private void ApplyClicked(object? sender, EventArgs e)
    {
        var requiresGuidance = _request.RequiredInput
                               && SelectedAction is TaskReviewAction.ApplyGuidanceAndResume
                                   or TaskReviewAction.RevisePlanWithGuidance;
        if (requiresGuidance && string.IsNullOrWhiteSpace(_guidanceBox.Text))
        {
            MessageBox.Show(
                this,
                "Enter guidance for the agent before applying this review action.",
                "Task review",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            _guidanceBox.Focus();
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private void UpdateGuidanceRequirement()
    {
        var required = _request.RequiredInput
                       && SelectedAction is TaskReviewAction.ApplyGuidanceAndResume
                           or TaskReviewAction.RevisePlanWithGuidance;
        _guidanceLabel.Text = required
            ? "Guidance for the agent (required)"
            : "Guidance for the agent (optional)";
        _guidanceBox.Enabled = SelectedAction != TaskReviewAction.CancelTask;
    }

    private static string DisplayAction(TaskReviewAction action)
        => action switch
        {
            TaskReviewAction.ApplyGuidanceAndResume => "Apply guidance and resume",
            TaskReviewAction.RevisePlanWithGuidance => "Revise plan using guidance",
            TaskReviewAction.ResumeUnchanged => "Resume unchanged",
            TaskReviewAction.CancelTask => "Cancel task",
            _ => action.ToString()
        };

    private sealed record ReviewActionItem(TaskReviewAction Action, string DisplayText)
    {
        public override string ToString() => DisplayText;
    }
}
