using System.ComponentModel;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;

// 确定性 UIA 靶标：文本、计数、复选框、按钮、模态框、画布。
// 提交后把表单值写入 args[0] 指定的 JSON，供 oracle 独立校验。
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        string mode = args.FirstOrDefault(arg => arg.StartsWith("--mode=", StringComparison.Ordinal))
                          ?.Substring("--mode=".Length)
                      ?? "default";
        string logPath = args.FirstOrDefault(arg => !arg.StartsWith("--", StringComparison.Ordinal))
                         ?? Path.Combine(AppContext.BaseDirectory, "uitarget.json");
        int rows = int.TryParse(
            args.FirstOrDefault(arg => arg.StartsWith("--rows=", StringComparison.Ordinal))
                ?.Substring("--rows=".Length),
            out int parsedRows)
            ? Math.Clamp(parsedRows, 1, 500)
            : 30;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (mode != "default")
        {
            Application.Run(BuildGridTarget(mode, rows));
            return;
        }

        var form = new Form
        {
            Text = "VSP UiTarget",
            Width = 640,
            Height = 520,
            StartPosition = FormStartPosition.CenterScreen,
        };

        var input = new TextBox { Name = "input", Left = 20, Top = 20, Width = 300 };
        var count = new TextBox { Name = "count", Left = 20, Top = 60, Width = 100, Text = "0" };
        var opt = new CheckBox { Name = "opt", Left = 20, Top = 95, Width = 140, Text = "Enable" };
        var submit = new Button { Name = "submit", Left = 20, Top = 130, Width = 100, Text = "Submit" };
        var modal = new Button { Name = "modal", Left = 140, Top = 130, Width = 100, Text = "Modal" };
        var result = new Label { Name = "result", Left = 20, Top = 170, Width = 300, Text = "idle" };
        var canvas = new Panel { Name = "canvas", Left = 20, Top = 210, Width = 200, Height = 160, BackColor = Color.White };
        // 用真实控件而不是自绘矩形：UIA 能稳定报告它的屏幕坐标，避免测试 oracle 与绘制点漂移。
        canvas.Paint += (_, e) =>
        {
            using var brush = new SolidBrush(Color.Red);
            e.Graphics.FillRectangle(brush, 40, 40, 24, 24);
        };

        submit.Click += (_, _) =>
        {
            var payload = new
            {
                input = input.Text,
                count = count.Text,
                opt = opt.Checked,
                submitted = true,
            };
            File.WriteAllText(logPath, JsonSerializer.Serialize(payload));
            result.Text = "OK";
        };

        modal.Click += (_, _) =>
        {
            var answer = MessageBox.Show(form, "Confirm?", "Modal", MessageBoxButtons.YesNo);
            if (answer == DialogResult.Yes)
            {
                File.AppendAllText(logPath + ".modal", "yes");
            }
            result.Text = "MODAL";
        };

        form.Controls.AddRange(new Control[] { input, count, opt, submit, modal, result, canvas });
        Application.Run(form);
    }

    /// <summary>
    /// 属性网格靶标：property-grid（两列 ListView）、whole-row（单列整行）、
    /// label-value（Label+TextBox 表格）、datagrid（DataGridView）。
    /// </summary>
    private static Form BuildGridTarget(string mode, int rows)
    {
        var form = new Form
        {
            Text = $"VSP {mode}",
            Width = 640,
            Height = 520,
            StartPosition = FormStartPosition.CenterScreen,
        };

        switch (mode)
        {
            case "real-property-grid":
            {
                var grid = new PropertyGrid
                {
                    Name = "realPropertyGrid",
                    Left = 20,
                    Top = 20,
                    Width = 560,
                    Height = 440,
                    PropertySort = PropertySort.NoSort,
                    HelpVisible = false,
                    ToolbarVisible = false,
                    SelectedObject = new DynamicPropertyBag(rows),
                };
                form.Controls.Add(grid);
                break;
            }

            case "reveal-grid":
            {
                var list = new ListView
                {
                    Name = "revealGrid",
                    Left = 20,
                    Top = 20,
                    Width = 560,
                    Height = 440,
                    View = View.Details,
                    FullRowSelect = true,
                    GridLines = true,
                    MultiSelect = false,
                };
                list.Columns.Add("Property", 180);
                list.Columns.Add("Value", 320);

                for (int index = 1; index <= rows; index++)
                {
                    list.Items.Add(new ListViewItem($"Prop{index}"));
                }

                var editor = new TextBox
                {
                    Name = "editor",
                    Left = 202,
                    Top = 20,
                    Width = 318,
                    Visible = false,
                };

                list.SelectedIndexChanged += (_, _) =>
                {
                    if (list.SelectedIndices.Count == 0)
                    {
                        editor.Visible = false;
                        return;
                    }

                    int index = list.SelectedIndices[0];
                    ListViewItem item = list.Items[index];
                    Rectangle bounds = list.GetItemRect(index);
                    editor.AccessibleName = item.Text;
                    editor.Text = $"Value{index + 1}";
                    editor.Bounds = new Rectangle(
                        list.Left + bounds.Left + 182,
                        list.Top + bounds.Top,
                        318,
                        Math.Max(20, bounds.Height));
                    editor.Visible = true;
                    editor.BringToFront();
                };

                form.Controls.Add(list);
                form.Controls.Add(editor);
                break;
            }

            case "property-grid":
            case "whole-row":
            {
                var list = new ListView
                {
                    Name = "propertyGrid",
                    Left = 20,
                    Top = 20,
                    Width = 560,
                    Height = 440,
                    View = View.Details,
                    FullRowSelect = true,
                    GridLines = true,
                };

                if (mode == "property-grid")
                {
                    list.Columns.Add("Name", 180);
                    list.Columns.Add("Value", 320);
                }
                else
                {
                    list.Columns.Add("Property", 540);
                }

                for (int index = 1; index <= 30; index++)
                {
                    var item = new ListViewItem(
                        mode == "property-grid" ? $"Prop{index}" : $"Prop{index}\tValue{index}");

                    if (mode == "property-grid")
                    {
                        item.SubItems.Add($"Value{index}");
                    }

                    list.Items.Add(item);
                }

                form.Controls.Add(list);
                break;
            }

            case "label-value":
            {
                var table = new TableLayoutPanel
                {
                    Name = "labelValueGrid",
                    Left = 20,
                    Top = 20,
                    Width = 560,
                    Height = 440,
                    ColumnCount = 2,
                    RowCount = 30,
                    AutoScroll = true,
                };
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

                for (int index = 1; index <= 30; index++)
                {
                    table.Controls.Add(
                        new Label
                        {
                            Name = $"label{index}",
                            Text = $"Prop{index}",
                            AutoSize = true,
                        },
                        0,
                        index - 1);
                    table.Controls.Add(
                        new TextBox
                        {
                            Name = $"value{index}",
                            Text = $"Value{index}",
                            Width = 320,
                        },
                        1,
                        index - 1);
                }

                form.Controls.Add(table);
                break;
            }

            case "datagrid":
            {
                var grid = new DataGridView
                {
                    Name = "dataGrid",
                    Left = 20,
                    Top = 20,
                    Width = 560,
                    Height = 440,
                    AllowUserToAddRows = false,
                    ReadOnly = true,
                };
                grid.Columns.Add("name", "Name");
                grid.Columns.Add("value", "Value");

                for (int index = 1; index <= 30; index++)
                {
                    grid.Rows.Add($"Prop{index}", $"Value{index}");
                }

                form.Controls.Add(grid);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(mode),
                    mode,
                    "支持 default/property-grid/whole-row/label-value/datagrid/real-property-grid/reveal-grid");
        }

        return form;
    }
}

/// <summary>动态属性包：让测试靶标可以在不生成 500 个 C# 属性的情况下提供大网格。</summary>
internal sealed class DynamicPropertyBag : ICustomTypeDescriptor
{
    private readonly PropertyDescriptorCollection _properties;

    public DynamicPropertyBag(int count)
    {
        _properties = new PropertyDescriptorCollection(
            Enumerable.Range(1, count).Select(index => (PropertyDescriptor)new DynamicPropertyDescriptor(index))
                .ToArray());
    }

    public AttributeCollection GetAttributes() => AttributeCollection.Empty;

    public string? GetClassName() => nameof(DynamicPropertyBag);

    public string? GetComponentName() => nameof(DynamicPropertyBag);

    public TypeConverter? GetConverter() => null;

    public EventDescriptor? GetDefaultEvent() => null;

    public PropertyDescriptor? GetDefaultProperty() => null;

    public object? GetEditor(Type editorBaseType) => null;

    public EventDescriptorCollection GetEvents() => EventDescriptorCollection.Empty;

    public EventDescriptorCollection GetEvents(Attribute[]? attributes) => EventDescriptorCollection.Empty;

    public PropertyDescriptorCollection GetProperties() => _properties;

    public PropertyDescriptorCollection GetProperties(Attribute[]? attributes) => _properties;

    public object? GetPropertyOwner(PropertyDescriptor? pd) => this;
}

internal sealed class DynamicPropertyDescriptor : PropertyDescriptor
{
    private readonly int _index;

    public DynamicPropertyDescriptor(int index)
        : base($"Prop{index}", null) => _index = index;

    public override Type ComponentType => typeof(DynamicPropertyBag);

    public override bool IsReadOnly => false;

    public override Type PropertyType => typeof(string);

    public override bool CanResetValue(object component) => false;

    public override object? GetValue(object? component) => $"Value{_index}";

    public override void ResetValue(object component)
    {
    }

    public override void SetValue(object? component, object? value)
    {
    }

    public override bool ShouldSerializeValue(object component) => false;
}
