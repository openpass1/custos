namespace Custos.Gui;

/// <summary>Show the local service's plain text, including the test restore guidance.</summary>
internal sealed class TaskPreviewForm : Form
{
    public TaskPreviewForm(string title, string text)
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = title;
        Icon = AppIcons.App();
        Size = new Size(840, 580);
        MinimumSize = new Size(380, 260);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Padding = new Padding(12);

        var close = new Button { Text = Strings.ButtonClose, AutoSize = true, DialogResult = DialogResult.Cancel };
        CancelButton = close;
        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 8, 0, 0),
        };
        bottom.Controls.Add(close);
        Controls.Add(new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            ReadOnly = true,
            Text = text.ReplaceLineEndings(),
        });
        Controls.Add(bottom);
    }
}
