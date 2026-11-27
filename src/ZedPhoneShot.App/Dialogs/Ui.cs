namespace ZedPhoneShot.App.Dialogs;

/// <summary>Shared pieces for the code-built windows, laid out so that they scale with the display DPI.</summary>
internal static class Ui
{
    /// <summary>Shared for the life of the app: a form does not dispose a font assigned to it.</summary>
    private static readonly Font DialogFont = new("Segoe UI", 9F);

    public static void Prepare(Form form, string title)
    {
        form.SuspendLayout();
        form.Text = title;
        form.AutoScaleDimensions = new SizeF(96, 96);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.Font = DialogFont;
        form.StartPosition = FormStartPosition.CenterScreen;
        form.FormBorderStyle = FormBorderStyle.FixedSingle;
        form.MaximizeBox = false;
        form.ShowIcon = false;
    }

    public static TableLayoutPanel Table(int columns)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = columns, AutoScroll = true, Padding = new Padding(12),
        };
        return table;
    }

    public static Label Text(string text, int width = 0) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left,
        MaximumSize = width > 0 ? new Size(width, 0) : Size.Empty,
        Margin = new Padding(3, 6, 3, 6),
    };

    public static Button Button(string text, EventHandler click)
    {
        var button = new Button { Text = text, AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        button.Click += click;
        return button;
    }

    public static FlowLayoutPanel ButtonBar(params Control[] buttons)
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8),
        };
        bar.Controls.AddRange(buttons);
        return bar;
    }

    public static void AddRow(this TableLayoutPanel table, params Control[] controls)
    {
        var row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        for (var column = 0; column < controls.Length; column++) table.Controls.Add(controls[column], column, row);
        if (controls.Length == 1) table.SetColumnSpan(controls[0], table.ColumnCount);
    }
}
