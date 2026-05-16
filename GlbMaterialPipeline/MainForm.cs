using System.Text.Json;

namespace GlbMaterialPipeline;

public sealed class MainForm : Form
{
    private readonly List<GlbListItem> _glbItems = [];
    private readonly Dictionary<string, ValidationReport> _validationByGlb = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MaterializeResult> _materializedByGlb = new(StringComparer.OrdinalIgnoreCase);

    private readonly TextBox _workspaceTextBox = new();
    private readonly TextBox _blenderTextBox = new();
    private readonly TextBox _ueProjectTextBox = new();
    private readonly TextBox _ueEditorTextBox = new();
    private readonly TextBox _outputTextBox = new();
    private readonly TextBox _packageTextBox = new();
    private readonly Label _summaryLabel = new();
    private readonly Label _progressLabel = new();
    private readonly ProgressBar _progressBar = new();
    private readonly RichTextBox _logBox = new();
    private readonly ListBox _glbListBox = new();
    private readonly Label _glbCountLabel = new();
    private readonly List<Control> _busyControls = [];
    private bool _isBusy;

    private readonly Color _pageColor = Color.FromArgb(246, 250, 255);
    private readonly Color _cardColor = Color.White;
    private readonly Color _lineColor = Color.FromArgb(210, 227, 255);
    private readonly Color _accentColor = Color.FromArgb(96, 157, 255);
    private readonly Color _selectedColor = Color.FromArgb(223, 237, 255);

    public MainForm()
    {
        Text = "GLB 材质导入工具";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1280, 820);
        Size = new Size(1380, 900);
        BackColor = _pageColor;

        BuildLayout();
        LoadConfig();
        RefreshSelectionSummary();
        Log("界面已初始化。");
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = _pageColor,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(18),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 63));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
        Controls.Add(root);

        var leftCard = CreateCard();
        var rightCard = CreateCard();
        root.Controls.Add(leftCard, 0, 0);
        root.Controls.Add(rightCard, 1, 0);

        BuildLeftPane(leftCard);
        BuildRightPane(rightCard);
    }

    private Panel CreateCard() => new()
    {
        Dock = DockStyle.Fill,
        BackColor = _cardColor,
        Margin = new Padding(10),
        Padding = new Padding(18),
    };

    private void BuildLeftPane(Panel parent)
    {
        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = _cardColor,
        };
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        parent.Controls.Add(outer);

        outer.Controls.Add(new Label
        {
            Text = "GLB 材质到 UE 流程",
            Font = new Font("Microsoft YaHei UI", 22, FontStyle.Bold),
            ForeColor = Color.FromArgb(34, 55, 89),
            Dock = DockStyle.Top,
            Height = 42,
        });

        outer.Controls.Add(new Label
        {
            Text = "白色底色、淡蓝选中、多 GLB 列表，产物与 UE 导入路径都严格按原始目录放置。",
            Font = new Font("Microsoft YaHei UI", 10),
            ForeColor = Color.FromArgb(94, 119, 156),
            Dock = DockStyle.Top,
            Height = 28,
            Margin = new Padding(0, 0, 0, 10),
        });

        var scroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = _cardColor,
            Padding = new Padding(0, 2, 6, 0),
        };
        outer.Controls.Add(scroll);

        var form = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 3,
            BackColor = _cardColor,
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        scroll.Controls.Add(form);

        AddField(form, 0, "工作区根目录", _workspaceTextBox, BrowseFolderInto(_workspaceTextBox, "选择工作区根目录"));
        AddField(form, 1, "Blender 路径", _blenderTextBox, BrowseFileInto(_blenderTextBox, "选择 Blender 可执行文件", "Executable|*.exe"));
        AddField(form, 2, "UE 工程", _ueProjectTextBox, () =>
        {
            BrowseFileInto(_ueProjectTextBox, "选择 UE 工程", "Unreal Project|*.uproject")();
            AutoFillEnvironmentFromCurrentSelection();
        });
        AddField(form, 3, "UE 编辑器", _ueEditorTextBox, BrowseFileInto(_ueEditorTextBox, "选择 UnrealEditor.exe", "Executable|*.exe"));

        form.Controls.Add(CreateFieldLabel("GLB 选择"), 0, 4);
        var glbPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Height = 230,
            BackColor = _cardColor,
            Padding = new Padding(0, 2, 0, 0),
        };
        form.Controls.Add(glbPanel, 1, 4);
        form.SetColumnSpan(glbPanel, 2);

        var glbToolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            BackColor = _cardColor,
            Padding = new Padding(0, 0, 0, 8),
        };
        glbPanel.Controls.Add(glbToolbar);
        glbToolbar.Controls.Add(CreateActionButton("选择单个 GLB", (_, _) => AddSingleGlb()));
        glbToolbar.Controls.Add(CreateSecondaryButton("遍历文件夹 GLB", (_, _) => AddGlbsFromFolder()));
        glbToolbar.Controls.Add(CreateSecondaryButton("移除当前", (_, _) => RemoveCurrentGlb()));
        glbToolbar.Controls.Add(CreateSecondaryButton("清空列表", (_, _) => ClearGlbList()));

        _glbCountLabel.Text = "当前共 0 个 GLB";
        _glbCountLabel.Font = new Font("Microsoft YaHei UI", 9);
        _glbCountLabel.ForeColor = Color.FromArgb(94, 119, 156);
        _glbCountLabel.AutoSize = true;
        _glbCountLabel.Padding = new Padding(8, 8, 0, 0);
        glbToolbar.Controls.Add(_glbCountLabel);

        _glbListBox.Dock = DockStyle.Fill;
        _glbListBox.BorderStyle = BorderStyle.FixedSingle;
        _glbListBox.BackColor = Color.White;
        _glbListBox.DrawMode = DrawMode.OwnerDrawFixed;
        _glbListBox.ItemHeight = 28;
        _glbListBox.HorizontalScrollbar = true;
        _glbListBox.SelectedIndexChanged += (_, _) => RefreshSelectionSummary();
        _glbListBox.DrawItem += DrawGlbListItem;
        glbPanel.Controls.Add(_glbListBox);

        AddField(form, 5, "当前 GLB 产物目录", _outputTextBox, null, true);
        AddField(form, 6, "当前 GLB UE 目录", _packageTextBox, null, true);

        var actionPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 3,
            BackColor = _cardColor,
            Margin = new Padding(0, 14, 0, 0),
        };
        actionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        actionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        actionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        outer.Controls.Add(actionPanel);

        AddActionRow(actionPanel, 0, "检查环境", async () => await CheckEnvironmentAsync(), true);
        AddActionRow(actionPanel, 0, "启动 Blender", () => { StartBlender(); return Task.CompletedTask; }, false, 1);
        AddActionRow(actionPanel, 0, "启动 UE", () => { StartUe(); return Task.CompletedTask; }, false, 2);
        AddActionRow(actionPanel, 1, "检查资源链", async () => await CheckResourcesAsync(), true);
        AddActionRow(actionPanel, 1, "Blender 上材质", async () => await MaterializeAsync(), true, 1);
        AddActionRow(actionPanel, 1, "导入 UE 工程", async () => await ImportToUeAsync(), true, 2);
        AddActionRow(actionPanel, 2, "一键执行全流程", async () => await RunFullPipelineAsync(), true);
    }

    private void BuildRightPane(Panel parent)
    {
        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = _cardColor,
        };
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        parent.Controls.Add(outer);

        outer.Controls.Add(new Label
        {
            Text = "当前状态",
            Font = new Font("Microsoft YaHei UI", 13, FontStyle.Bold),
            ForeColor = Color.FromArgb(34, 55, 89),
            Dock = DockStyle.Top,
            Height = 30,
        });

        _summaryLabel.Text = "等待操作。";
        _summaryLabel.Dock = DockStyle.Top;
        _summaryLabel.Font = new Font("Microsoft YaHei UI", 10);
        _summaryLabel.ForeColor = Color.FromArgb(58, 76, 107);
        _summaryLabel.Padding = new Padding(12);
        _summaryLabel.AutoSize = false;
        _summaryLabel.Height = 110;
        _summaryLabel.BackColor = Color.FromArgb(243, 248, 255);
        outer.Controls.Add(_summaryLabel);

        var progressPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            BackColor = _cardColor,
            Margin = new Padding(0, 12, 0, 0),
        };
        progressPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        progressPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _progressLabel.Text = "当前任务进度：0%";
        _progressLabel.Dock = DockStyle.Top;
        _progressLabel.Font = new Font("Microsoft YaHei UI", 10);
        _progressLabel.ForeColor = Color.FromArgb(58, 76, 107);
        _progressLabel.Height = 26;
        progressPanel.Controls.Add(_progressLabel, 0, 0);

        _progressBar.Dock = DockStyle.Top;
        _progressBar.Height = 18;
        _progressBar.Minimum = 0;
        _progressBar.Maximum = 100;
        _progressBar.Style = ProgressBarStyle.Continuous;
        progressPanel.Controls.Add(_progressBar, 0, 1);
        outer.Controls.Add(progressPanel);

        outer.Controls.Add(new Label
        {
            Text = "日志",
            Font = new Font("Microsoft YaHei UI", 13, FontStyle.Bold),
            ForeColor = Color.FromArgb(34, 55, 89),
            Dock = DockStyle.Top,
            Height = 30,
            Margin = new Padding(0, 14, 0, 0),
        });

        _logBox.Dock = DockStyle.Fill;
        _logBox.ReadOnly = true;
        _logBox.BorderStyle = BorderStyle.FixedSingle;
        _logBox.BackColor = Color.White;
        _logBox.Font = new Font("Consolas", 10);
        _logBox.ForeColor = Color.FromArgb(47, 65, 94);
        outer.Controls.Add(_logBox);
    }

    private void AddField(TableLayoutPanel form, int row, string label, TextBox textBox, Action? browseAction, bool readOnly = false)
    {
        while (form.RowStyles.Count <= row)
        {
            form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        form.Controls.Add(CreateFieldLabel(label), 0, row);

        textBox.Dock = DockStyle.Top;
        textBox.Margin = new Padding(0, 6, 8, 12);
        textBox.ReadOnly = readOnly;
        textBox.BorderStyle = BorderStyle.FixedSingle;
        textBox.BackColor = readOnly ? Color.FromArgb(248, 251, 255) : Color.White;
        textBox.Font = new Font("Microsoft YaHei UI", 10);
        textBox.Height = 30;
        form.Controls.Add(textBox, 1, row);

        if (browseAction is null)
        {
            return;
        }

        var button = CreateSecondaryButton("浏览", (_, _) => browseAction());
        button.Margin = new Padding(0, 4, 0, 10);
        form.Controls.Add(button, 2, row);
    }

    private Label CreateFieldLabel(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Top,
        Font = new Font("Microsoft YaHei UI", 10, FontStyle.Bold),
        ForeColor = Color.FromArgb(47, 65, 94),
        Height = 30,
        TextAlign = ContentAlignment.MiddleLeft,
    };

    private void AddActionRow(TableLayoutPanel panel, int row, string text, Func<Task> action, bool accent, int column = 0)
    {
        while (panel.RowStyles.Count <= row)
        {
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        var button = accent
            ? CreateActionButton(text, async (_, _) => await action())
            : CreateSecondaryButton(text, async (_, _) => await action());
        button.Margin = new Padding(0, 0, 10, 10);
        panel.Controls.Add(button, column, row);
    }

    private Button CreateActionButton(string text, EventHandler onClick)
    {
        var button = CreateBaseButton(text);
        button.BackColor = _accentColor;
        button.ForeColor = Color.White;
        button.FlatAppearance.BorderColor = _accentColor;
        button.Click += onClick;
        _busyControls.Add(button);
        return button;
    }

    private Button CreateSecondaryButton(string text, EventHandler onClick)
    {
        var button = CreateBaseButton(text);
        button.BackColor = Color.White;
        button.ForeColor = Color.FromArgb(47, 65, 94);
        button.FlatAppearance.BorderColor = _lineColor;
        button.Click += onClick;
        _busyControls.Add(button);
        return button;
    }

    private static Button CreateBaseButton(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Height = 36,
        Padding = new Padding(14, 6, 14, 6),
        FlatStyle = FlatStyle.Flat,
        Font = new Font("Microsoft YaHei UI", 10, FontStyle.Bold),
        Cursor = Cursors.Hand,
    };

    private void LoadConfig()
    {
        var config = PipelineService.LoadConfig();
        _workspaceTextBox.Text = config.WorkspaceRoot;
        _blenderTextBox.Text = config.BlenderPath;
        _ueProjectTextBox.Text = config.UeProjectPath;
        _ueEditorTextBox.Text = config.UeEditorPath;

        foreach (var glbPath in config.SelectedGlbPaths.Where(File.Exists))
        {
            AddGlbPath(glbPath, false);
        }

        if (_glbListBox.Items.Count > 0)
        {
            _glbListBox.SelectedIndex = 0;
        }
    }

    private void SaveConfig()
    {
        PipelineService.SaveConfig(new AppConfig
        {
            WorkspaceRoot = _workspaceTextBox.Text.Trim(),
            BlenderPath = _blenderTextBox.Text.Trim(),
            UeProjectPath = _ueProjectTextBox.Text.Trim(),
            UeEditorPath = _ueEditorTextBox.Text.Trim(),
            SelectedGlbPaths = _glbItems.Select(item => item.SourcePath).ToList(),
        });
    }

    private Action BrowseFolderInto(TextBox target, string title) => () =>
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = title,
            UseDescriptionForTitle = true,
        };
        if (Directory.Exists(target.Text))
        {
            dialog.InitialDirectory = target.Text;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            target.Text = dialog.SelectedPath;
            SaveConfig();
        }
    };

    private Action BrowseFileInto(TextBox target, string title, string filter) => () =>
    {
        using var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true,
        };
        if (File.Exists(target.Text))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(target.Text);
            dialog.FileName = Path.GetFileName(target.Text);
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            target.Text = dialog.FileName;
            SaveConfig();
        }
    };

    private void AddSingleGlb()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择单个 GLB",
            Filter = "GLB Model|*.glb",
            Multiselect = false,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        AddGlbPath(dialog.FileName, true);
    }

    private void AddGlbsFromFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择包含 GLB 的文件夹",
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var glbFiles = PipelineService.DiscoverGlbFiles(dialog.SelectedPath);
        foreach (var glbFile in glbFiles)
        {
            AddGlbPath(glbFile, false);
        }

        RefreshSelectionSummary();
        SaveConfig();
        Log($"已从文件夹载入 {glbFiles.Count} 个 GLB：{dialog.SelectedPath}");
    }

    private void AddGlbPath(string glbPath, bool selectAfterAdd)
    {
        var item = PipelineService.CreateGlbItem(glbPath);
        if (_glbItems.Any(existing => string.Equals(existing.SourcePath, item.SourcePath, StringComparison.OrdinalIgnoreCase)))
        {
            if (selectAfterAdd)
            {
                _glbListBox.SelectedItem = _glbItems.First(existing => string.Equals(existing.SourcePath, item.SourcePath, StringComparison.OrdinalIgnoreCase));
            }
            return;
        }

        _glbItems.Add(item);
        _glbListBox.Items.Add(item);

        if (string.IsNullOrWhiteSpace(_workspaceTextBox.Text) && !string.IsNullOrWhiteSpace(item.WorkspaceRoot))
        {
            _workspaceTextBox.Text = item.WorkspaceRoot;
        }

        if (selectAfterAdd || _glbListBox.SelectedIndex < 0)
        {
            _glbListBox.SelectedItem = item;
        }

        RefreshSelectionSummary();
        SaveConfig();
    }

    private void RemoveCurrentGlb()
    {
        if (_glbListBox.SelectedItem is not GlbListItem item)
        {
            return;
        }

        _validationByGlb.Remove(item.SourcePath);
        _materializedByGlb.Remove(item.SourcePath);
        _glbItems.RemoveAll(existing => string.Equals(existing.SourcePath, item.SourcePath, StringComparison.OrdinalIgnoreCase));
        _glbListBox.Items.Remove(item);

        RefreshSelectionSummary();
        SaveConfig();
    }

    private void ClearGlbList()
    {
        _glbItems.Clear();
        _validationByGlb.Clear();
        _materializedByGlb.Clear();
        _glbListBox.Items.Clear();
        RefreshSelectionSummary();
        SaveConfig();
    }

    private void RefreshSelectionSummary()
    {
        _glbCountLabel.Text = $"当前共 {_glbItems.Count} 个 GLB";

        if (_glbListBox.SelectedItem is not GlbListItem item)
        {
            _outputTextBox.Text = string.Empty;
            _packageTextBox.Text = string.Empty;
            return;
        }

        _outputTextBox.Text = item.OutputPaths.SourceDirectory;
        _packageTextBox.Text = item.UePackagePath;
    }

    private void DrawGlbListItem(object? sender, DrawItemEventArgs e)
    {
        e.DrawBackground();
        if (e.Index < 0 || e.Index >= _glbListBox.Items.Count)
        {
            return;
        }

        var item = (GlbListItem)_glbListBox.Items[e.Index]!;
        var isSelected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        var font = e.Font ?? _glbListBox.Font;
        using var backBrush = new SolidBrush(isSelected ? _selectedColor : Color.White);
        using var textBrush = new SolidBrush(Color.FromArgb(47, 65, 94));
        e.Graphics.FillRectangle(backBrush, e.Bounds);
        e.Graphics.DrawString(item.SourcePath, font, textBrush, e.Bounds.Left + 8, e.Bounds.Top + 5);
        e.DrawFocusRectangle();
    }

    private IReadOnlyList<GlbListItem> SelectedItems() => _glbItems.ToList();

    private void AutoFillEnvironmentFromCurrentSelection()
    {
        var firstGlb = SelectedItems().FirstOrDefault()?.SourcePath;
        if (string.IsNullOrWhiteSpace(firstGlb))
        {
            return;
        }

        var workspaceRoot = PipelineService.FindWorkspaceRoot(firstGlb);
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && string.IsNullOrWhiteSpace(_workspaceTextBox.Text))
        {
            _workspaceTextBox.Text = workspaceRoot;
        }
    }

    private async Task CheckEnvironmentAsync()
    {
        var glbPath = SelectedItems().FirstOrDefault()?.SourcePath;
        var workspaceRoot = _workspaceTextBox.Text.Trim();
        var blenderPath = _blenderTextBox.Text.Trim();
        var ueProjectPath = _ueProjectTextBox.Text.Trim();
        var ueEditorPath = _ueEditorTextBox.Text.Trim();

        await RunBusyAsync("检查环境", async () =>
        {
            var environment = PipelineService.CheckEnvironment(
                glbPath,
                workspaceRoot,
                blenderPath,
                ueProjectPath,
                ueEditorPath);

            ApplyEnvironmentState(
                string.IsNullOrWhiteSpace(workspaceRoot)
                    ? PipelineService.FindWorkspaceRoot(glbPath ?? string.Empty) ?? _workspaceTextBox.Text
                    : workspaceRoot,
                environment.BlenderPath,
                environment.UeEditorPath);

            Log(JsonSerializer.Serialize(environment, new JsonSerializerOptions { WriteIndented = true }));
            SetSummary($"环境检查完成。Blender={(string.IsNullOrWhiteSpace(environment.BlenderPath) ? "缺失" : "就绪")}，UE={(string.IsNullOrWhiteSpace(environment.UeEditorPath) ? "缺失" : "就绪")}。");
            UpdateProgress(1, 1, "检查环境完成");
            SaveConfigSafe();
            await Task.CompletedTask;
        });
    }

    private async Task CheckEnvironmentLegacyAsync()
    {
        await RunBusyAsync("检查环境", async () =>
        {
            var glbPath = SelectedItems().FirstOrDefault()?.SourcePath;
            var environment = PipelineService.CheckEnvironment(
                glbPath,
                _workspaceTextBox.Text.Trim(),
                _blenderTextBox.Text.Trim(),
                _ueProjectTextBox.Text.Trim(),
                _ueEditorTextBox.Text.Trim());

            _workspaceTextBox.Text = string.IsNullOrWhiteSpace(_workspaceTextBox.Text)
                ? PipelineService.FindWorkspaceRoot(glbPath ?? string.Empty) ?? _workspaceTextBox.Text
                : _workspaceTextBox.Text;
            _blenderTextBox.Text = environment.BlenderPath ?? _blenderTextBox.Text;
            _ueEditorTextBox.Text = environment.UeEditorPath ?? _ueEditorTextBox.Text;

            Log(JsonSerializer.Serialize(environment, new JsonSerializerOptions { WriteIndented = true }));
            SetSummary($"环境检查完成。Blender={(string.IsNullOrWhiteSpace(environment.BlenderPath) ? "缺失" : "就绪")}，UE={(string.IsNullOrWhiteSpace(environment.UeEditorPath) ? "缺失" : "就绪")}。");
            SaveConfig();
            await Task.CompletedTask;
        });
    }

    private void StartBlender()
    {
        var blenderPath = _blenderTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(blenderPath))
        {
            MessageBox.Show(this, "请先检查环境或指定 Blender 路径。", "缺少 Blender", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string? blendPath = null;
        if (_glbListBox.SelectedItem is GlbListItem item && _materializedByGlb.TryGetValue(item.SourcePath, out var result))
        {
            blendPath = result.OutputBlend;
        }

        PipelineService.StartBlender(blenderPath, blendPath);
        Log("已启动 Blender。");
    }

    private void StartUe()
    {
        var ueEditorPath = _ueEditorTextBox.Text.Trim();
        var ueProjectPath = _ueProjectTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(ueEditorPath) || string.IsNullOrWhiteSpace(ueProjectPath))
        {
            MessageBox.Show(this, "请先检查环境或指定 UE 路径。", "缺少 UE 路径", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        PipelineService.StartUe(ueEditorPath, ueProjectPath);
        Log("已启动 Unreal Editor。");
    }

    private async Task CheckResourcesAsync()
    {
        var items = SelectedItems().ToList();
        EnsureReadyForBatch(items);
        var blenderPath = _blenderTextBox.Text.Trim();

        await RunBusyAsync("检查资源链", async () =>
        {
            var failedItems = new List<string>();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                UpdateProgress(index, items.Count, $"检查资源链 {index + 1}/{items.Count}");
                try
                {
                    Log($"开始检查资源链：{item.SourcePath}");
                    var report = await PipelineService.ValidateCurrentGlbAsync(item, blenderPath, Log);
                    _validationByGlb[item.SourcePath] = report;
                    Log(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：资源链检查失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            UpdateProgress(items.Count, items.Count, "检查资源链完成");
            SetSummary(failedItems.Count == 0
                ? $"资源链检查完成，共处理 {items.Count} 个 GLB。"
                : $"资源链检查完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
        });
    }

    private async Task MaterializeAsync()
    {
        var items = SelectedItems().ToList();
        EnsureReadyForBatch(items);
        var blenderPath = _blenderTextBox.Text.Trim();

        await RunBusyAsync("Blender 上材质", async () =>
        {
            var failedItems = new List<string>();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                UpdateProgress(index, items.Count, $"Blender 上材质 {index + 1}/{items.Count}");
                try
                {
                    if (!_validationByGlb.TryGetValue(item.SourcePath, out var validation))
                    {
                        validation = await PipelineService.ValidateCurrentGlbAsync(item, blenderPath, Log);
                        _validationByGlb[item.SourcePath] = validation;
                    }

                    Log($"开始材质化：{item.SourcePath}");
                    var result = await PipelineService.MaterializeAsync(item, blenderPath, validation, Log);
                    _materializedByGlb[item.SourcePath] = result;
                    Log(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：Blender 材质化失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            UpdateProgress(items.Count, items.Count, "Blender 上材质完成");
            SetSummary(failedItems.Count == 0
                ? $"Blender 材质化完成，共处理 {items.Count} 个 GLB。"
                : $"Blender 材质化完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
        });
    }

    private async Task ImportToUeAsync()
    {
        var items = SelectedItems().ToList();
        EnsureReadyForBatch(items);
        var workspaceRoot = _workspaceTextBox.Text.Trim();
        var blenderPath = _blenderTextBox.Text.Trim();
        var ueProjectPath = _ueProjectTextBox.Text.Trim();
        var ueEditorPath = _ueEditorTextBox.Text.Trim();
        var environment = PipelineService.CheckEnvironment(
            items.First().SourcePath,
            workspaceRoot,
            blenderPath,
            ueProjectPath,
            ueEditorPath);

        await RunBusyAsync("导入 UE 工程", async () =>
        {
            var failedItems = new List<string>();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                UpdateProgress(index, items.Count, $"导入 UE {index + 1}/{items.Count}");
                try
                {
                    if (!_materializedByGlb.TryGetValue(item.SourcePath, out var materialized))
                    {
                        throw new InvalidOperationException($"GLB 尚未材质化：{item.SourcePath}");
                    }

                    Log($"开始导入 UE：{item.SourcePath} -> {item.UePackagePath}");
                    var importResult = await PipelineService.ImportToUeAsync(
                        item,
                        materialized,
                        ueProjectPath,
                        environment.UeCmdPath ?? throw new InvalidOperationException("未找到 UnrealEditor-Cmd.exe。"),
                        Log);
                    Log(JsonSerializer.Serialize(importResult, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：UE 导入失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            UpdateProgress(items.Count, items.Count, "导入 UE 完成");
            SetSummary(failedItems.Count == 0
                ? $"UE 导入完成，共处理 {items.Count} 个 GLB。"
                : $"UE 导入完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
        });
    }

    private async Task RunFullPipelineAsync()
    {
        var items = SelectedItems().ToList();
        EnsureReadyForBatch(items);
        var workspaceRoot = _workspaceTextBox.Text.Trim();
        var blenderPath = _blenderTextBox.Text.Trim();
        var ueProjectPath = _ueProjectTextBox.Text.Trim();
        var ueEditorPath = _ueEditorTextBox.Text.Trim();
        var environment = PipelineService.CheckEnvironment(
            items.First().SourcePath,
            workspaceRoot,
            blenderPath,
            ueProjectPath,
            ueEditorPath);

        _blenderTextBox.Text = environment.BlenderPath ?? _blenderTextBox.Text;
        _ueEditorTextBox.Text = environment.UeEditorPath ?? _ueEditorTextBox.Text;

        await RunBusyAsync("一键执行全流程", async () =>
        {
            var failedItems = new List<string>();
            var resolvedBlenderPath = environment.BlenderPath ?? blenderPath;
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                UpdateProgress(index, items.Count, $"全流程 {index + 1}/{items.Count}");
                try
                {
                    Log($"全流程处理：{item.SourcePath}");
                    var validation = await PipelineService.ValidateCurrentGlbAsync(item, resolvedBlenderPath, Log);
                    _validationByGlb[item.SourcePath] = validation;

                    var materialized = await PipelineService.MaterializeAsync(item, resolvedBlenderPath, validation, Log);
                    _materializedByGlb[item.SourcePath] = materialized;

                    var importResult = await PipelineService.ImportToUeAsync(
                        item,
                        materialized,
                        ueProjectPath,
                        environment.UeCmdPath ?? throw new InvalidOperationException("未找到 UnrealEditor-Cmd.exe。"),
                        Log);
                    Log(JsonSerializer.Serialize(importResult, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：全流程失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            UpdateProgress(items.Count, items.Count, "全流程完成");
            SetSummary(failedItems.Count == 0
                ? $"全流程完成，共处理 {items.Count} 个 GLB。"
                : $"全流程完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
            SaveConfigSafe();
        });
    }

    private async Task RunBusyAsync(string label, Func<Task> action)
    {
        if (_isBusy)
        {
            return;
        }

        _isBusy = true;
        SetBusyState(true);
        UpdateProgress(0, 1, $"{label} 准备中");
        try
        {
            Log($"{label} 开始。");
            await Task.Run(action);
            Log($"{label} 完成。");
        }
        catch (Exception exception)
        {
            Log(exception.ToString());
            SetSummary($"{label} 失败：{exception.Message}");
            MessageBox.Show(this, exception.Message, "执行失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusyState(false);
            _isBusy = false;
        }
    }

    private void SetBusyState(bool busy)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => SetBusyState(busy));
            return;
        }

        foreach (var control in _busyControls)
        {
            control.Enabled = !busy;
        }

        UseWaitCursor = busy;
    }

    private void UpdateProgress(int completed, int total, string text)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateProgress(completed, total, text));
            return;
        }

        var safeTotal = Math.Max(total, 1);
        var clampedCompleted = Math.Clamp(completed, 0, safeTotal);
        var percent = (int)Math.Round(clampedCompleted * 100d / safeTotal);
        _progressBar.Value = Math.Clamp(percent, _progressBar.Minimum, _progressBar.Maximum);
        _progressLabel.Text = $"{text}：{percent}%";
    }

    private async Task CheckResourcesLegacyAsync()
    {
        await RunBusyAsync("检查资源链", async () =>
        {
            var items = SelectedItems();
            EnsureReadyForBatch(items);
            var blenderPath = _blenderTextBox.Text.Trim();
            var failedItems = new List<string>();

            foreach (var item in items)
            {
                try
                {
                    Log($"开始检查资源链：{item.SourcePath}");
                    var report = await PipelineService.ValidateMaterialChainAsync(item, blenderPath, Log);
                    _validationByGlb[item.SourcePath] = report;
                    Log(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：资源链检查失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            SetSummary(failedItems.Count == 0
                ? $"资源链检查完成，共处理 {items.Count} 个 GLB。"
                : $"资源链检查完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
        });
    }

    private async Task MaterializeLegacyAsync()
    {
        await RunBusyAsync("Blender 上材质", async () =>
        {
            var items = SelectedItems();
            EnsureReadyForBatch(items);
            var blenderPath = _blenderTextBox.Text.Trim();
            var failedItems = new List<string>();

            foreach (var item in items)
            {
                try
                {
                    if (!_validationByGlb.TryGetValue(item.SourcePath, out var validation))
                    {
                        validation = await PipelineService.ValidateMaterialChainAsync(item, blenderPath, Log);
                        _validationByGlb[item.SourcePath] = validation;
                    }

                    Log($"开始材质化：{item.SourcePath}");
                    var result = await PipelineService.MaterializeAsync(item, blenderPath, validation, Log);
                    _materializedByGlb[item.SourcePath] = result;
                    Log(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：Blender 材质化失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            SetSummary(failedItems.Count == 0
                ? $"Blender 材质化完成，共处理 {items.Count} 个 GLB。"
                : $"Blender 材质化完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
        });
    }

    private async Task ImportToUeLegacyAsync()
    {
        await RunBusyAsync("导入 UE 工程", async () =>
        {
            var items = SelectedItems();
            EnsureReadyForBatch(items);
            var environment = PipelineService.CheckEnvironment(
                items.First().SourcePath,
                _workspaceTextBox.Text.Trim(),
                _blenderTextBox.Text.Trim(),
                _ueProjectTextBox.Text.Trim(),
                _ueEditorTextBox.Text.Trim());
            var failedItems = new List<string>();

            foreach (var item in items)
            {
                try
                {
                    if (!_materializedByGlb.TryGetValue(item.SourcePath, out var materialized))
                    {
                        throw new InvalidOperationException($"GLB 尚未材质化：{item.SourcePath}");
                    }

                    Log($"开始导入 UE：{item.SourcePath} -> {item.UePackagePath}");
                    var importResult = await PipelineService.ImportToUeAsync(
                        item,
                        materialized,
                        _ueProjectTextBox.Text.Trim(),
                        environment.UeCmdPath ?? throw new InvalidOperationException("未找到 UnrealEditor-Cmd.exe。"),
                        Log);
                    Log(JsonSerializer.Serialize(importResult, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：UE 导入失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            SetSummary(failedItems.Count == 0
                ? $"UE 导入完成，共处理 {items.Count} 个 GLB。"
                : $"UE 导入完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
        });
    }

    private async Task RunFullPipelineLegacyAsync()
    {
        await RunBusyAsync("一键执行全流程", async () =>
        {
            var items = SelectedItems();
            EnsureReadyForBatch(items);
            var environment = PipelineService.CheckEnvironment(
                items.First().SourcePath,
                _workspaceTextBox.Text.Trim(),
                _blenderTextBox.Text.Trim(),
                _ueProjectTextBox.Text.Trim(),
                _ueEditorTextBox.Text.Trim());

            _blenderTextBox.Text = environment.BlenderPath ?? _blenderTextBox.Text;
            _ueEditorTextBox.Text = environment.UeEditorPath ?? _ueEditorTextBox.Text;

            var failedItems = new List<string>();

            foreach (var item in items)
            {
                try
                {
                    Log($"全流程处理：{item.SourcePath}");
                    var validation = await PipelineService.ValidateMaterialChainAsync(item, environment.BlenderPath ?? _blenderTextBox.Text.Trim(), Log);
                    _validationByGlb[item.SourcePath] = validation;

                    var materialized = await PipelineService.MaterializeAsync(item, environment.BlenderPath ?? _blenderTextBox.Text.Trim(), validation, Log);
                    _materializedByGlb[item.SourcePath] = materialized;

                    var importResult = await PipelineService.ImportToUeAsync(
                        item,
                        materialized,
                        _ueProjectTextBox.Text.Trim(),
                        environment.UeCmdPath ?? throw new InvalidOperationException("未找到 UnrealEditor-Cmd.exe。"),
                        Log);
                    Log(JsonSerializer.Serialize(importResult, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception)
                {
                    failedItems.Add(item.DisplayName);
                    Log($"警告：全流程失败，已跳过 {item.SourcePath}");
                    Log(exception.ToString());
                }
            }

            SetSummary(failedItems.Count == 0
                ? $"全流程完成，共处理 {items.Count} 个 GLB。"
                : $"全流程完成，成功 {items.Count - failedItems.Count} / {items.Count}，失败 {failedItems.Count}。");
            SaveConfig();
        });
    }

    private void EnsureReadyForBatch(IReadOnlyList<GlbListItem> items)
    {
        if (items.Count == 0)
        {
            throw new InvalidOperationException("当前没有选中的 GLB。");
        }

        SaveConfig();
    }

    private async Task RunBusyLegacyAsync(string label, Func<Task> action)
    {
        Enabled = false;
        try
        {
            Log($"{label} 开始。");
            await action();
            Log($"{label} 完成。");
        }
        catch (Exception exception)
        {
            Log(exception.ToString());
            SetSummary($"{label} 失败：{exception.Message}");
            MessageBox.Show(this, exception.Message, "执行失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            Enabled = true;
        }
    }

    private void ApplyEnvironmentState(string workspaceRoot, string? blenderPath, string? ueEditorPath)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ApplyEnvironmentState(workspaceRoot, blenderPath, ueEditorPath));
            return;
        }

        _workspaceTextBox.Text = workspaceRoot;
        _blenderTextBox.Text = blenderPath ?? _blenderTextBox.Text;
        _ueEditorTextBox.Text = ueEditorPath ?? _ueEditorTextBox.Text;
    }

    private void SaveConfigSafe()
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action(SaveConfigSafe));
            return;
        }

        SaveConfig();
    }

    private void Log(string message)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => Log(message));
            return;
        }

        _logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        _logBox.ScrollToCaret();
    }

    private void SetSummary(string text)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => SetSummary(text));
            return;
        }

        _summaryLabel.Text = text;
    }
}
