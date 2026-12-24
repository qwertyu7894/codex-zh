using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CodexZhLauncher
{
    internal sealed class MainWindow : Window
    {
        // 配色：Apple 浅色（macOS 观感）
        //   白底 + 浅灰卡片 + 发丝分隔线；强调色只留一个克制的主蓝。
        //   高饱和色只在"状态点/错误"这类小面积地方出现，避免整屏发艳。
        private readonly SolidColorBrush Accent = Brush("#0071E3");        // 主蓝（主操作按钮）
        private readonly SolidColorBrush AccentHover = Brush("#0077ED");
        private readonly SolidColorBrush AccentPressed = Brush("#0062C4");
        private readonly SolidColorBrush Restart = Brush("#5856D6");       // systemIndigo（重启/中性）
        private readonly SolidColorBrush RestartHover = Brush("#6E6CE0");
        private readonly SolidColorBrush RestartPressed = Brush("#4644B8");
        private readonly SolidColorBrush Success = Brush("#34C759");       // systemGreen，仅用于状态点
        private readonly SolidColorBrush TextPrimary = Brush("#1D1D1F");
        private readonly SolidColorBrush TextSecondary = Brush("#6E6E73");
        private readonly SolidColorBrush TextTertiary = Brush("#8E8E93");   // 状态详情的标签列
        private readonly SolidColorBrush BorderColor = Brush("#E5E5EA");   // 发丝线
        private readonly SolidColorBrush CanvasColor = Brush("#FFFFFF");
        private readonly SolidColorBrush LogColor = Brush("#F7F7F9");      // 日志卡片：比白底深一档
        private readonly SolidColorBrush Warning = Brush("#C93400");
        private readonly SolidColorBrush Danger = Brush("#D70015");

        private readonly DispatcherTimer stateTimer;
        private Image logoImage;
        private Ellipse statusDot;
        private TextBlock statusText;
        private TextBlock detailText;
        private Grid detailGrid;          // 结构化详情（标签 + 值）
        private TextBlock[] detailKeys;   // 标签列
        private TextBlock[] detailValues; // 值列
        private TextBlock primaryLabel;
        private Button primaryButton;
        private ProgressBar progress;
        private RichTextBox logBox;
        private CodexInstall currentInstall;
        private LaunchReport lastLaunchReport;
        private bool busy;
        private bool polling;
        private bool restartButtonMode;
        private int missingPollCount;
        private int lastRunningCount = -1;
        private string shutdownFailureDetail;
        private bool copyCleanupAsked;
        private bool legacyCopyReported;
        // 上次启动失败/未完全生效的原因。UpdatePresentation 会被状态轮询反复调用，
        // 必须留一个字段把失败状态撑住，否则几秒后就会被“已就绪”覆盖。
        private string lastLaunchFailure;

        /// <summary>
        /// 上次失败的诊断。界面用它显示"该做什么"，比 <see cref="lastLaunchFailure"/>
        /// 那段技术文案有用得多。为 null 时回退到 lastLaunchFailure。
        /// </summary>
        private Diagnostic lastFailureDiagnostic;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr windowHandle,
            int attribute,
            ref int attributeValue,
            int attributeSize);

        public MainWindow()
        {
            Title = AppInfo.BrandName;
            Width = 820;
            Height = 620;
            MinWidth = 720;
            MinHeight = 500;
            ResizeMode = ResizeMode.CanResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = CanvasColor;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Content = BuildLayout();
            ApplyToolIcon();

            stateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            stateTimer.Tick += async delegate { await PollStateAsync(); };
            SourceInitialized += delegate { ApplyLightTitleBar(); };
            Loaded += async delegate
            {
                AppendLog("工具已启动，正在检测 Codex Desktop。", TextSecondary);
                await DetectInstallAsync();
                stateTimer.Start();
                // 本工具**不在启动时联网**。更新由用户自己触发，点主按钮下方的「检查更新」。
                // 代价是不主动点就不知道有新版本，所以这里明说一句。
                AppendLog("想检查新版本：点「检查更新」。", TextSecondary);
            };
            Closed += delegate { stateTimer.Stop(); };
        }

        private UIElement BuildLayout()
        {
            var root = new Grid
            {
                Margin = new Thickness(32, 24, 32, 28),
                Background = CanvasColor
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 0 顶栏
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 1 状态 + 主操作
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 2 进度条
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 3 日志标题
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });   // 4 日志

            AddAt(root, BuildHeader(), 0);
            AddAt(root, BuildHero(), 1);

            progress = new ProgressBar
            {
                Height = 2,
                Margin = new Thickness(0, 0, 0, 18),
                BorderThickness = new Thickness(0),
                Background = BorderColor,
                Foreground = Accent,
                IsIndeterminate = true,
                Opacity = 0
            };
            AddAt(root, progress, 2);
            AddAt(root, BuildLogHeader(), 3);
            AddAt(root, BuildLogPanel(), 4);
            return root;
        }

        private UIElement BuildHeader()
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 20) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            logoImage = new Image
            {
                Width = 36,
                Height = 36,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(logoImage, 0);
            grid.Children.Add(logoImage);

            var title = new TextBlock
            {
                Text = AppInfo.BrandName,
                Foreground = TextPrimary,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(title, 1);
            grid.Children.Add(title);

            var aboutButton = BuildIconButton("\uE946", "关于");
            aboutButton.Click += delegate
            {
                new AboutWindow(this).ShowDialog();
            };
            Grid.SetColumn(aboutButton, 2);
            grid.Children.Add(aboutButton);
            return grid;
        }

        /// <summary>
        /// 状态区：左边是唯一的主动作，右边用一句话说清"现在是什么情况"。
        /// 更新入口紧贴主按钮下方 —— 找得到，但不抢主操作的视线。
        /// </summary>
        private UIElement BuildHero()
        {
            var border = new Border
            {
                BorderBrush = BorderColor,
                BorderThickness = new Thickness(0, 1, 0, 1),
                Padding = new Thickness(0, 22, 0, 22)
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 0 主操作
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 1 竖分隔线
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });   // 2 状态

            var actions = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 0, 0)
            };
            primaryButton = BuildPrimaryButton();
            actions.Children.Add(primaryButton);
            actions.Children.Add(BuildUpdateRow());
            Grid.SetColumn(actions, 0);
            grid.Children.Add(actions);

            // 竖分隔线：按钮和状态各自成块，不再挤在一起
            var divider = new Border
            {
                Width = 1,
                Background = BorderColor,
                Margin = new Thickness(32, 0, 32, 0),
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetColumn(divider, 1);
            grid.Children.Add(divider);

            var statusGrid = new Grid { VerticalAlignment = VerticalAlignment.Top };
            statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            statusDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = TextSecondary,
                Margin = new Thickness(1, 7, 13, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            Grid.SetColumn(statusDot, 0);
            statusGrid.Children.Add(statusDot);

            var stack = new StackPanel();
            statusText = new TextBlock
            {
                Text = "正在检测 Codex",
                Foreground = TextPrimary,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            // 详情默认是结构化的「标签 + 值」三行；SetStatus 传的普通文案走 detailText。
            detailGrid = BuildDetailGrid();
            detailText = new TextBlock
            {
                Text = "",
                Foreground = TextSecondary,
                FontSize = 12,
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            stack.Children.Add(statusText);
            stack.Children.Add(detailGrid);
            stack.Children.Add(detailText);
            Grid.SetColumn(stack, 1);
            statusGrid.Children.Add(stack);
            Grid.SetColumn(statusGrid, 2);
            grid.Children.Add(statusGrid);

            border.Child = grid;
            return border;
        }

        /// <summary>
        /// 结构化详情：左边一列灰色小标签，右边一列值。最多三行，多的折叠掉。
        /// </summary>
        private Grid BuildDetailGrid()
        {
            var grid = new Grid { Margin = new Thickness(0, 9, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            detailKeys = new TextBlock[3];
            detailValues = new TextBlock[3];
            for (int i = 0; i < 3; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var key = new TextBlock
                {
                    Foreground = TextTertiary,
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 14, 5),
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetRow(key, i);
                Grid.SetColumn(key, 0);
                grid.Children.Add(key);
                detailKeys[i] = key;

                var value = new TextBlock
                {
                    Foreground = TextSecondary,
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 0, 5),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetRow(value, i);
                Grid.SetColumn(value, 1);
                grid.Children.Add(value);
                detailValues[i] = value;
            }
            return grid;
        }

        /// <summary>用结构化的「标签 + 值」显示详情；pairs 为 null 时退回纯文字。</summary>
        private void SetDetail(string[][] pairs)
        {
            if (pairs == null || pairs.Length == 0)
            {
                detailGrid.Visibility = Visibility.Collapsed;
                detailText.Visibility = Visibility.Visible;
                return;
            }
            detailText.Visibility = Visibility.Collapsed;
            detailGrid.Visibility = Visibility.Visible;
            for (int i = 0; i < detailKeys.Length; i++)
            {
                var has = i < pairs.Length && !String.IsNullOrWhiteSpace(pairs[i][1]);
                detailKeys[i].Visibility = has ? Visibility.Visible : Visibility.Collapsed;
                detailValues[i].Visibility = has ? Visibility.Visible : Visibility.Collapsed;
                if (has)
                {
                    detailKeys[i].Text = pairs[i][0];
                    detailValues[i].Text = pairs[i][1];
                }
            }
        }

        private UIElement BuildUpdateRow()
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 8, 0, 0)
            };
            row.Children.Add(new TextBlock
            {
                Text = "v" + AppInfo.Version,
                Foreground = TextSecondary,
                FontSize = 12,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(BuildUpdateButton());
            return row;
        }

        private UIElement BuildLogHeader()
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(new TextBlock
            {
                Text = "运行日志",
                Foreground = TextPrimary,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });

            var openLogButton = BuildOpenLogLink();
            Grid.SetColumn(openLogButton, 1);
            grid.Children.Add(openLogButton);
            return grid;
        }

        private Button BuildOpenLogLink()
        {
            var openLogButton = BuildTextLink("打开日志目录", TextSecondary);
            openLogButton.Click += delegate
            {
                Directory.CreateDirectory(AppLog.DirectoryPath);
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppLog.DirectoryPath,
                    UseShellExecute = true
                });
            };
            return openLogButton;
        }

        private UIElement BuildLogPanel()
        {
            var border = new Border
            {
                Background = LogColor,
                BorderBrush = BorderColor,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8)
            };
            logBox = new RichTextBox
            {
                IsReadOnly = true,
                IsDocumentEnabled = false,
                Background = Brushes.Transparent,
                Foreground = TextPrimary,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(16, 13, 16, 13),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                FontSize = 12
            };
            logBox.Document.Blocks.Clear();
            border.Child = logBox;
            return border;
        }

        private Button BuildPrimaryButton()
        {
            var icon = new TextBlock
            {
                Text = "\uE768",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 15,
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            primaryLabel = new TextBlock
            {
                Text = "汉化并启动",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            var foregroundBinding = new Binding("Foreground")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
            };
            icon.SetBinding(TextBlock.ForegroundProperty, foregroundBinding);
            primaryLabel.SetBinding(TextBlock.ForegroundProperty, foregroundBinding);

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(icon);
            content.Children.Add(primaryLabel);

            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Button.ForegroundProperty, Brush("#FFFFFF")));   // 蓝底白字
            var button = new Button
            {
                Content = content,
                Width = 200,
                Height = 44,
                Background = Accent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Style = style,
                Template = CreatePrimaryButtonTemplate()
            };
            button.Click += async delegate
            {
                if (currentInstall == null)
                    await SelectPortableAsync();
                else if (CodexProcessManager.Scan(currentInstall).TotalPotentialCount > 0)
                    await ConfirmCloseAndRestartAsync();
                else
                    await LaunchChineseAsync();
            };
            return button;
        }

        private Button BuildIconButton(string glyph, string tooltip)
        {
            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = glyph,
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 15,
                    Foreground = TextSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                },
                Width = 30,
                Height = 30,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = tooltip,
                Template = CreateIconButtonTemplate()
            };
            return button;
        }

        private ControlTemplate CreatePrimaryButtonTemplate()
        {
            return CreatePrimaryButtonTemplate(AccentHover, AccentPressed);
        }

        private ControlTemplate CreatePrimaryButtonTemplate(Brush hoverColor, Brush pressedColor)
        {
            var template = CreateButtonTemplate(5);
            var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, hoverColor, "ButtonBorder"));
            template.Triggers.Add(hover);
            var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty, pressedColor, "ButtonBorder"));
            template.Triggers.Add(pressed);
            var disabled = new Trigger { Property = Button.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#E9E9ED"), "ButtonBorder"));
            disabled.Setters.Add(new Setter(Button.ForegroundProperty, Brush("#AEAEB2")));
            template.Triggers.Add(disabled);
            return template;
        }

        private Button BuildUpdateButton()
        {
            // 矢量刷新箭头：不用 Segoe MDL2 字形（部分机器上小字号会缺笔画）
            var icon = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M17.65,6.35 C16.2,4.9 14.21,4 12,4 C7.58,4 4.01,7.58 4.01,12 C4.01,16.42 7.58,20 12,20 C15.73,20 18.84,17.45 19.73,14 L17.65,14 C16.83,16.33 14.61,18 12,18 C8.69,18 6,15.31 6,12 C6,8.69 8.69,6 12,6 C13.66,6 15.14,6.69 16.22,7.78 L13,11 L20,11 L20,4 L17.65,6.35 Z"),
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = "检查更新",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);
            var foregroundBinding = new Binding("Foreground")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
            };
            icon.SetBinding(System.Windows.Shapes.Path.FillProperty, foregroundBinding);
            label.SetBinding(TextBlock.ForegroundProperty, foregroundBinding);

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(icon);
            content.Children.Add(label);

            var button = new Button
            {
                Content = content,
                Height = 26,
                Padding = new Thickness(7, 0, 7, 0),
                Background = Brushes.Transparent,
                Foreground = Accent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = "检查 " + AppInfo.BrandName + " 工具的新版本",
                Template = CreateTextLinkTemplate()
            };
            button.Click += delegate
            {
                new AboutWindow(this, true).ShowDialog();
            };
            return button;
        }

        /// <summary>次要动作用文字链接：默认无底色无边框，悬停才浮出浅灰圆角底。</summary>
        private Button BuildTextLink(string text, Brush foreground)
        {
            var label = new TextBlock
            {
                Text = text,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);
            label.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });
            return new Button
            {
                Content = label,
                Height = 26,
                Padding = new Thickness(7, 0, 7, 0),
                Background = Brushes.Transparent,
                Foreground = foreground,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Template = CreateTextLinkTemplate()
            };
        }

        private ControlTemplate CreateTextLinkTemplate()
        {
            var template = CreateButtonTemplate(4);
            var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#F2F2F7"), "ButtonBorder"));
            template.Triggers.Add(hover);
            var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty, BorderColor, "ButtonBorder"));
            template.Triggers.Add(pressed);
            return template;
        }

        private ControlTemplate CreateIconButtonTemplate()
        {
            var template = CreateButtonTemplate(4);
            var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, BorderColor, "ButtonBorder"));
            template.Triggers.Add(hover);
            return template;
        }

        private static ControlTemplate CreateButtonTemplate(double cornerRadius)
        {
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "ButtonBorder";
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            presenter.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
            border.AppendChild(presenter);
            template.VisualTree = border;
            return template;
        }

        /// <summary>
        /// 安装记录存在、但可执行文件还不在（商店升级窗口、杀软隔离等）。
        /// 这种情况不能当成"已检测到" —— 否则用户点启动才看到失败。
        /// </summary>
        private static bool HasUsableExecutable(CodexInstall install)
        {
            try
            {
                return install != null &&
                    !String.IsNullOrWhiteSpace(install.ExecutablePath) &&
                    File.Exists(install.ExecutablePath);
            }
            catch
            {
                return false;
            }
        }

        private async Task DetectInstallAsync()
        {
            if (busy) return;
            var failed = false;
            SetBusy(true, "正在检测 Codex", "读取本机安装状态");
            try
            {
                // 用"原始安装"而不是副本：运行时注入必须作用在原始安装上，
                // 副本只是磁盘补丁那一版留下的旧快照（它会把汉化钉死在旧版本）。
                // 回退走磁盘补丁时，LaunchCoordinator 会自己去解析副本。
                currentInstall = await CodexDiscovery.DetectSourceInstallAsync();

                // 商店版升级时，包仓库里可能只剩一条记录、exe 还没落盘。
                // CodexInstall.IsValid 对商店包恒为 true，不额外查一下会把
                // “正在升级”显示成“已检测到”，点启动才失败。
                if (currentInstall != null && !HasUsableExecutable(currentInstall))
                {
                    AppLog.Write("detect.install.not-ready path=" +
                        (currentInstall.ExecutablePath ?? "(空)"));
                    currentInstall = null;
                }

                // 源安装被卸载、只剩本地化副本时，仍然允许用副本继续
                // （补丁引擎里也有同样的回退；这里让 GUI 入口也能走到它）。
                if (currentInstall == null)
                {
                    var fallback = await CodexDiscovery.DetectAsync();
                    if (fallback != null && fallback.IsValid && HasUsableExecutable(fallback))
                    {
                        currentInstall = fallback;
                        AppendLog("未检测到原始安装，使用现有本地化副本继续。", Warning);
                    }
                }

                ReportLegacyCopiesOnce();
                missingPollCount = 0;
                if (currentInstall != null)
                {
                    // "版本"取的是副本 resources\owl-app.ini 的 AppVersion，不是 Appx 包编号，
                    // 所以别写成"包版本"。
                    AppendLog("已检测到 " + currentInstall.DisplayName + "，版本 " + currentInstall.Version + "。", Accent);
                    if (LocalizationRuntime.HasLocalizedCopy)
                    {
                        AppendLog("检测到本地化副本（约 2 GB，位于 %USERPROFILE%\\.codex\\codex-zh）。"
                            + "启动时会直接使用它；Codex 升级后会自动重新复制。", TextSecondary);
                    }
                }
                else
                {
                    // 商店版升级时包目录会短暂消失，这段时间检测必然失败。
                    // 说清楚"可能正在升级"，比只报"未检测到"少一轮来回。
                    AppendLog("未检测到 Codex Desktop（若它正在自动升级，工具会自动重试）。"
                        + "也可以手动选择可执行文件。", Warning);
                }
            }
            catch (Exception ex)
            {
                failed = true;
                currentInstall = null;
                SetStatus("检测失败", ex.Message, Danger);
                AppendLog("检测失败：" + ex.Message, Danger);
                AppLog.Write("detect.failed " + ex);
            }
            finally
            {
                SetBusy(false, null, null);
                if (failed)
                {
                    primaryLabel.Text = "选择 Codex";
                    primaryButton.IsEnabled = true;
                }
                else
                {
                    UpdatePresentation();
                }
            }
        }

        private void ReportLegacyCopiesOnce()
        {
            if (legacyCopyReported) return;
            legacyCopyReported = true;
            foreach (var candidate in LegacyCopyDiscovery.Find(LocalizationPaths.ConfigDirectory))
            {
                AppendLog(candidate.Kind == "inaccessible" || candidate.Kind == "reparse-point"
                    ? "无法核实疑似历史副本 %USERPROFILE%\\.codex\\codex-localized，未作更改。"
                    : "发现疑似历史或第三方副本 %USERPROFILE%\\.codex\\codex-localized；"
                        + "来源和配置依赖尚未核实，本工具未删除，请勿仅凭目录名称直接清理。", Warning);
                AppLog.Write("copy.legacy.detected kind=" + candidate.Kind);
            }
        }

        private async Task PollStateAsync()
        {
            if (busy || polling) return;
            polling = true;
            try
            {
                if (currentInstall == null)
                {
                    missingPollCount++;
                    if (missingPollCount >= 5)
                        await DetectInstallAsync();
                }
                else
                {
                    UpdatePresentation();
                }
            }
            finally
            {
                polling = false;
            }
        }

        private void UpdatePresentation()
        {
            if (busy) return;
            if (currentInstall == null || !currentInstall.IsValid)
            {
                SetStatus("未找到 Codex", "选择 Codex.exe 或 ChatGPT.exe", Danger);
                SetRestartButtonMode(false);
                primaryLabel.Text = "选择 Codex";
                primaryButton.IsEnabled = true;
                lastRunningCount = 0;
                return;
            }

            var running = CodexDiscovery.CountRunningCodexProcesses(currentInstall);
            if (running != lastRunningCount)
            {
                if (running > 0)
                    AppendLog("检测到 Codex 正在运行（" + running + " 个相关进程）。", TextSecondary);
                else if (lastRunningCount > 0)
                    AppendLog("Codex 已完全退出，可以重新汉化启动。", TextSecondary);
                lastRunningCount = running;
            }

            if (running > 0)
            {
                SetRestartButtonMode(true);
                if (!String.IsNullOrWhiteSpace(shutdownFailureDetail))
                {
                    SetStatus("无法关闭全部 Codex 进程", shutdownFailureDetail, Danger);
                    primaryLabel.Text = "重试关闭并重启";
                }
                else if (lastLaunchReport != null)
                {
                    var statusTitle = lastLaunchReport.Complete
                        ? "汉化已完成，Codex 正在运行"
                        : lastLaunchReport.LocaleApplied
                            ? "界面已汉化，菜单仍有遗漏"
                            : lastLaunchReport.MenuApplied
                                ? "菜单已汉化，界面待确认"
                                : "汉化未完全生效";
                    SetStatus(statusTitle, lastLaunchReport.Message, lastLaunchReport.Complete ? Success : Warning);
                    primaryLabel.Text = "重新汉化并重启";
                }
                else
                {
                    SetStatus("Codex 正在运行", "可关闭当前进程并以中文模式重新启动", Warning);
                    primaryLabel.Text = "关闭并汉化重启";
                }
                primaryButton.IsEnabled = true;
                return;
            }

            shutdownFailureDetail = null;
            lastLaunchReport = null;
            SetRestartButtonMode(false);

            // 启动失败/汉化未完全生效：保留错误状态，不要让轮询把它改成“已就绪”。
            if (!String.IsNullOrEmpty(lastLaunchFailure))
            {
                // 有诊断就用它的标题当状态栏主文案（一句话说清是什么问题），
                // 第一步动作当副文案 —— 状态栏放不下五步，但"先做这个"能让
                // 用户立刻知道方向。完整步骤在下方日志区。
                if (lastFailureDiagnostic != null)
                {
                    var hint = lastFailureDiagnostic.Actions.Count > 0
                        ? "先做这个：" + lastFailureDiagnostic.Actions[0]
                        : lastFailureDiagnostic.Cause;
                    SetStatus(lastFailureDiagnostic.Title, hint ?? "", Danger);
                }
                else
                {
                    SetStatus("上次汉化失败", lastLaunchFailure, Danger);
                }
                primaryLabel.Text = "重试汉化并启动";
                primaryButton.IsEnabled = true;
                return;
            }

            var source = currentInstall.Kind == "Microsoft Store"
                ? "Microsoft Store · 包版本 " + currentInstall.Version
                : currentInstall.DisplayName + " · " + currentInstall.Version;
            if (LocalizationRuntime.HasLocalizedCopy)
            {
                // 有副本就直接用它：启动只要 1 秒，而且 Codex 升级后磁盘补丁路线
                // 会自动重拷。不再每次先空等 40 多秒去试注定失败的注入。
                SetStatus("已就绪 · 使用本地化副本", new[]
                {
                    new[] { "来源", source },
                    new[] { "启动方式", "直接使用已汉化的本地化副本（约 2 GB）" },
                    new[] { "升级后", "Codex 升级后自动重新复制" }
                }, Success);
            }
            else
            {
                SetStatus("已就绪", new[]
                {
                    new[] { "来源", source },
                    new[] { "启动方式", "先尝试运行时注入，失败则复制副本并打补丁" }
                }, Success);
            }
            primaryLabel.Text = "汉化并启动";
            primaryButton.IsEnabled = true;
        }

        private async Task LaunchChineseAsync()
        {
            if (busy || currentInstall == null) return;
            shutdownFailureDetail = null;
            lastLaunchReport = null;
            lastLaunchFailure = null;
            lastFailureDiagnostic = null;
            SetBusy(true, "正在汉化并启动", "请稍候，进度会显示在下方日志中");
            AppendLog("开始启动中文版 Codex。", Accent);
            AppLog.Write("ui.launch.begin locale=zh-CN");

            // 路线/成败必须在 finally 之前捕获：UpdatePresentation 会在没有 Codex
            // 进程时把 lastLaunchReport 清空，之后再读就拿不到路线了（会误删副本）。
            string routeMode = null;
            bool launchComplete = false;

            try
            {
                // 路线决策全在 LaunchCoordinator：先试运行时注入，失败自动回退磁盘补丁。
                var report = await LaunchCoordinator.LaunchAsync(
                    currentInstall,
                    "zh-CN",
                    delegate(string message) { AppendLog(message, TextSecondary); });
                lastLaunchReport = report;
                routeMode = report.Mode;
                launchComplete = report.Complete;
                if (launchComplete)
                {
                    lastLaunchFailure = null;
                    lastFailureDiagnostic = null;
                }
                else
                {
                    lastFailureDiagnostic = report.Diagnostic;
                    lastLaunchFailure = String.IsNullOrWhiteSpace(report.Message)
                        ? "汉化未完全生效"
                        : report.Message;
                }

                if (String.Equals(report.Mode, "patch", StringComparison.Ordinal))
                {
                    // 注意：日志面板是纯文本，不渲染 Markdown —— 别在这里用 **强调**，
                    // 星号会被原样打出来（踩过）。
                    AppendLog("本次走的是磁盘补丁路线" +
                        (String.IsNullOrWhiteSpace(report.FallbackReason)
                            ? "。"
                            : "（运行时注入未成功：" + report.FallbackReason + "）"), Warning);
                }
                else
                {
                    AppendLog("本次走的是运行时注入路线 —— 汉化作用在当前版本上，" +
                        "Codex 升级后不需要重打。" + (String.IsNullOrWhiteSpace(report.InjectionDetail) ? "" : "（" + report.InjectionDetail + "）"), TextSecondary);
                }
                AppendLog("界面语言：" + (report.LocaleApplied ? "已确认中文" : "未确认"), report.LocaleApplied ? Accent : Warning);
                AppendLog("原生菜单：" + (report.MenuApplied ? "已全部覆盖" : "仍有未翻译项"), report.MenuApplied ? Accent : Warning);
                if (!String.IsNullOrWhiteSpace(report.LocaleDetail))
                    AppendLog("语言详情：" + report.LocaleDetail, TextSecondary);
                if (!String.IsNullOrWhiteSpace(report.MenuDetail))
                    AppendLog("菜单详情：" + report.MenuDetail, TextSecondary);

                // 失败时把诊断的分步指引逐条打进日志，一条一行 ——
                // 日志区是纯文本，挤成一段用户读不下去。
                if (!report.Complete && report.Diagnostic != null)
                {
                    AppendLog(report.Diagnostic.Title, Danger);
                    if (!String.IsNullOrWhiteSpace(report.Diagnostic.Cause))
                        AppendLog(report.Diagnostic.Cause, TextSecondary);
                    for (int i = 0; i < report.Diagnostic.Actions.Count; i++)
                        AppendLog((i + 1).ToString() + ". " + report.Diagnostic.Actions[i], Warning);
                }
                else
                {
                    AppendLog(report.Message, report.Complete ? Accent : Warning);
                }
            }
            catch (Exception ex)
            {
                // 这一层接的是协调器本身抛的异常（探测、启动进程等），
                // 不是 PatchInstaller 已经分类过的失败 —— 那些走 report.Diagnostic。
                lastFailureDiagnostic = Diagnostics.FromException(ex, "启动");
                lastLaunchFailure = lastFailureDiagnostic.ToDisplayText();
                AppendLog("启动失败：" + lastFailureDiagnostic.Title, Danger);
                if (!String.IsNullOrWhiteSpace(lastFailureDiagnostic.Cause))
                    AppendLog(lastFailureDiagnostic.Cause, TextSecondary);
                for (int i = 0; i < lastFailureDiagnostic.Actions.Count; i++)
                    AppendLog((i + 1).ToString() + ". " + lastFailureDiagnostic.Actions[i], Warning);
                AppLog.Write("launch.ui.failed diag=" + lastFailureDiagnostic.Code + " " + ex);
            }
            finally
            {
                SetBusy(false, null, null);
                UpdatePresentation();
            }

            // 变体版（build.ps1 -DesktopShortcut）才建图标：指向**本工具自身**，
            // 让客户"跑一次 → 桌面出现图标 → 以后双击图标进中文版"。
            // 主版本的 AppInfo.CreateDesktopShortcut 恒为 false，这里什么都不做 ——
            // 原因见 LocalizationRuntime.RefreshShortcutsAsync 的注释。
            if (AppInfo.CreateDesktopShortcut && launchComplete)
            {
                await LocalizationRuntime.RefreshShortcutsAsync(
                    currentInstall,
                    delegate(string message) { AppendLog(message, TextSecondary); });
            }

            // 启动成功之后的收尾（刻意放在 finally 之外：
            // C# 5 不允许在 finally 子句里 await，CS1984）：
            // 重新探测 —— 回退路线可能刚把副本重拷过，版本号变了。
            if (launchComplete)
            {
                await DetectInstallAsync();
            }

            // 只有“本次确实成功走了运行时注入”才考虑清理副本。
            // 补丁路线/失败/路线未知一律不问、更不能删 —— 副本是补丁路线的必需品。
            // 每会话最多看一次；"以后不再问"由 AppSettings 持久化。
            if (launchComplete &&
                String.Equals(routeMode, "inject", StringComparison.Ordinal) &&
                !copyCleanupAsked)
            {
                copyCleanupAsked = true;
                OfferCopyCleanup(routeMode, launchComplete);
            }
        }

        /// <summary>
        /// 询问是否删除旧的本地化副本。
        ///
        /// **只在副本确实用不上的时候才问。** 副本是磁盘补丁路线的必需品：本机
        /// 注入能用时才多余。有些机器上注入永远起不来（实测客户机报"拒绝访问"），
        /// 汉化**每次都要靠这份副本** —— 那种情况下既不该问、更不能删，删了下次
        /// 还得重拷 2 GB。
        ///
        /// 用户答复会持久化（见 <see cref="AppSettings"/>）：
        ///   · 选过"否" → 以后不再问；
        ///   · 选过"是"但当时删不掉（Codex 正跑在副本里，文件被占用）→ 下次启动
        ///     静默重试，不再弹框打扰。
        ///
        /// 仅处理当前固定副本根目录。配置虽然在同级目录，里面的 MCP/notify
        /// 却可能引用副本内部文件；删除前必须检查引用，不能只看配置文件放在哪里。
        /// </summary>
        private void OfferCopyCleanup(string launchMode, bool launchComplete)
        {
            if (!launchComplete || !LocalizationRuntime.HasLocalizedCopy) return;

            var root = LocalizationRuntime.LocalizedRoot;
            var decision = AppSettings.Get(AppSettings.CopyCleanupKey);

            // 选过"否"：不再提。
            if (String.Equals(decision, AppSettings.CopyCleanupDeclined, StringComparison.Ordinal))
                return;

            // 本次汉化走的是磁盘补丁 —— 中文版 Codex 正跑在这份副本里。
            // 此刻删不掉（文件被占用），而且副本正是汉化的必需品。
            if (String.Equals(launchMode, "patch", StringComparison.Ordinal))
            {
                AppendLog("本机运行时注入不可用，汉化靠的是本地化副本 —— 这份副本不能删，" +
                    "删了下次要重拷约 2 GB。", TextSecondary);
                AppLog.Write("copy.cleanup.skip route=patch");
                return;
            }

            // 失败/路线未知：同样不能删。只有确认注入成功才允许删副本。
            if (!String.Equals(launchMode, "inject", StringComparison.Ordinal))
            {
                AppendLog("本次启动没有确认注入成功，本地化副本不能删。", TextSecondary);
                AppLog.Write("copy.cleanup.skip route=" + (launchMode ?? "unknown"));
                return;
            }

            var cleanupRequest = CreateCopyCleanupRequest(root, launchMode, launchComplete);
            var safety = CopyCleanupGuard.Check(cleanupRequest);
            if (safety.State != CopyCleanupState.ClearWithinScope)
            {
                ReportCopyCleanupBlocked(safety);
                return;
            }

            // 旧批准不是安全证明；静默重试也要在真正清理前重新读取配置。
            if (String.Equals(decision, AppSettings.CopyCleanupApproved, StringComparison.Ordinal))
            {
                TryDeleteCopy(cleanupRequest, false);
                return;
            }

            var answer = MessageBox.Show(
                this,
                "检测到本地化副本：\n\n%USERPROFILE%\\.codex\\codex-zh\n\n" +
                "本次运行时注入已成功。本次检查未发现 Codex 配置引用此副本。\n" +
                "是否把它移到回收站？（约 2 GB）\n\n" +
                "操作前会再次检查 config.toml 与浏览器宿主配置；发现依赖或无法检查时会保留目录。\n" +
                "工具不会自动改写 MCP、notify 等配置。\n\n" +
                "选「否」以后不再询问。",
                "清理旧的本地化副本",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);

            if (answer != MessageBoxResult.Yes)
            {
                AppSettings.Set(AppSettings.CopyCleanupKey, AppSettings.CopyCleanupDeclined);
                AppendLog("已保留本地化副本（约 2 GB），以后不再询问。", TextSecondary);
                AppLog.Write("copy.cleanup.declined");
                return;
            }

            AppSettings.Set(AppSettings.CopyCleanupKey, AppSettings.CopyCleanupApproved);
            TryDeleteCopy(cleanupRequest, true);
        }

        private static CopyCleanupRequest CreateCopyCleanupRequest(string root, string mode, bool launchComplete)
        {
            return new CopyCleanupRequest
            {
                CopyRoot = root,
                ExpectedRoot = LocalizationPaths.Root,
                DefaultConfigDirectory = LocalizationPaths.ConfigDirectory,
                CodexHome = Environment.GetEnvironmentVariable("CODEX_HOME"),
                ResolveEnvironment = Environment.GetEnvironmentVariable,
                Mode = mode,
                LaunchComplete = launchComplete,
                Approved = false
            };
        }

        private void ReportCopyCleanupBlocked(CopyCleanupResult result)
        {
            AppendLog(result.State == CopyCleanupState.Referenced
                ? "配置仍依赖本地化副本，已保留目录；工具未修改配置。"
                : "无法完成副本清理安全检查，已保留目录；工具未修改配置。", Warning);
            AppLog.Write("copy.cleanup.blocked " + result.Describe());
        }

        /// <summary>统一保护首次确认与旧批准重试；无法回收时绝不改成永久删除。</summary>
        private void TryDeleteCopy(CopyCleanupRequest request, bool explainFailure)
        {
            try
            {
                request.Approved = true;
                var result = CopyCleanupGuard.TryCleanup(request,
                    delegate(string path)
                    {
                        AppendLog("正在把本地化副本移到回收站…", TextSecondary);
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                            Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
                    });
                if (result.State != CopyCleanupState.ClearWithinScope)
                {
                    ReportCopyCleanupBlocked(result);
                    return;
                }
                AppendLog("本地化副本已移到回收站；确认不再需要后可自行清空。", Accent);
                AppLog.Write("copy.cleanup.recycled");
            }
            catch (Exception ex)
            {
                // Shell/IO 异常可能带个人路径，只记异常类型，不写原文。
                AppLog.Write("copy.cleanup.failed type=" + ex.GetType().Name);
                AppendLog(explainFailure
                    ? "副本未能移到回收站（可能被占用），未执行永久删除。请先核实配置依赖，勿直接手工删除。"
                    : "副本仍无法安全回收，已跳过本次清理。", TextSecondary);
            }
            UpdatePresentation();
        }

        private async Task ConfirmCloseAndRestartAsync()
        {
            if (busy || currentInstall == null) return;
            var running = CodexProcessManager.Scan(currentInstall);
            if (running.TotalPotentialCount == 0)
            {
                await LaunchChineseAsync();
                return;
            }

            var answer = MessageBox.Show(
                this,
                "Codex 正在运行。\n\n工具会先请求正常退出；等待 5 秒后仍未退出的相关进程将被强制终止，然后自动以中文模式重新启动。\n\n正在执行的任务和未保存输入可能丢失。确定继续吗？",
                "确认关闭并重启",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                AppendLog("用户取消了关闭并重启操作。", TextSecondary);
                AppLog.Write("ui.restart.cancelled");
                return;
            }

            shutdownFailureDetail = null;
            lastLaunchReport = null;
            var restart = false;
            SetBusy(true, "正在关闭 Codex", "先正常退出，超时后再强制终止");
            AppendLog("用户已确认关闭并汉化重启。", Warning);
            AppLog.Write("ui.restart.confirmed");
            try
            {
                var report = await CodexProcessManager.ShutdownAsync(
                    currentInstall,
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(8),
                    delegate(string message) { AppendLog(message, TextSecondary); });
                var shutdownSummary =
                    "关闭统计：初始 " + report.InitialCount +
                    "，请求正常关闭 " + report.GracefulRequested +
                    "，正常退出 " + report.GracefulExited +
                    "，尝试强制终止 " + report.ForceAttempted +
                    "，强制终止 " + report.ForceTerminated +
                    "，剩余 " + report.RemainingCount + "。";
                AppendLog(shutdownSummary, report.Success ? Accent : Warning);
                AppLog.Write("ui.restart." + shutdownSummary);
                foreach (var error in report.Errors)
                    AppendLog(error, Danger);

                if (!report.Success)
                {
                    var ids = report.FailedProcessIds.Count == 0
                        ? "未知"
                        : String.Join(", ", report.FailedProcessIds.ConvertAll(delegate(int id) { return id.ToString(); }).ToArray());
                    shutdownFailureDetail = "仍有 " + report.RemainingCount + " 个候选进程，PID：" + ids;
                    SetStatus("无法关闭全部 Codex 进程", shutdownFailureDetail, Danger);
                    AppendLog("安全起见，已停止自动重启。", Danger);
                    return;
                }

                lastRunningCount = 0;
                AppendLog("等待系统释放单实例锁，然后重新启动。", TextSecondary);
                await Task.Delay(750);
                restart = true;
            }
            catch (Exception ex)
            {
                shutdownFailureDetail = ex.Message;
                SetStatus("关闭失败", ex.Message, Danger);
                AppendLog("关闭失败：" + ex.Message, Danger);
                AppLog.Write("restart.shutdown.failed " + ex);
            }
            finally
            {
                SetBusy(false, null, null);
                if (!restart) UpdatePresentation();
            }

            if (restart) await LaunchChineseAsync();
        }

        private async Task SelectPortableAsync()
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择 Codex Desktop",
                Filter = "Codex Desktop|Codex.exe;ChatGPT.exe|可执行文件|*.exe",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true) return;

            try
            {
                currentInstall = CodexDiscovery.UsePortableExecutable(dialog.FileName);
                AppendLog("已选择便携版：" + dialog.FileName, Accent);
                UpdatePresentation();
            }
            catch (Exception ex)
            {
                SetStatus("无法使用所选文件", ex.Message, Danger);
                AppendLog("选择便携版失败：" + ex.Message, Danger);
                AppLog.Write("portable.select.failed " + ex);
            }
            await Task.FromResult(0);
        }

        private void ApplyToolIcon()
        {
            try
            {
                var icon = AppIcon.Load();
                if (icon == null) return;
                Icon = icon;
                logoImage.Source = icon;
            }
            catch (Exception ex)
            {
                AppLog.Write("icon.load.failed " + ex.Message);
            }
        }

        private void SetBusy(bool value, string title, string detail)
        {
            busy = value;
            progress.Opacity = value ? 1 : 0;
            primaryButton.IsEnabled = !value;
            if (value) primaryLabel.Text = "正在处理";
            if (title != null) SetStatus(title, detail ?? "", TextSecondary);
        }

        private void SetRestartButtonMode(bool value)
        {
            if (primaryButton == null || restartButtonMode == value) return;
            restartButtonMode = value;
            primaryButton.Background = value ? Restart : Accent;
            primaryButton.Template = value
                ? CreatePrimaryButtonTemplate(RestartHover, RestartPressed)
                : CreatePrimaryButtonTemplate();
        }

        private void SetStatus(string title, string detail, Brush color)
        {
            SetDetail(null);
            statusText.Text = title;
            detailText.Text = detail ?? "";
            detailText.ToolTip = String.IsNullOrWhiteSpace(detail) ? null : detail;
            statusDot.Fill = color;
        }

        /// <summary>结构化状态：详情按「标签 + 值」分行显示，适合"已就绪"这类信息量大的状态。</summary>
        private void SetStatus(string title, string[][] pairs, Brush color)
        {
            statusText.Text = title;
            SetDetail(pairs);
            detailText.Text = "";
            detailText.ToolTip = null;
            statusDot.Fill = color;
        }

        private void AppendLog(string message, Brush color)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action<string, Brush>(AppendLog), message, color);
                return;
            }
            if (logBox == null || String.IsNullOrWhiteSpace(message)) return;
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
            paragraph.Inlines.Add(new Run(DateTime.Now.ToString("HH:mm:ss") + "  ") { Foreground = TextSecondary });
            paragraph.Inlines.Add(new Run(message) { Foreground = color });
            logBox.Document.Blocks.Add(paragraph);
            logBox.ScrollToEnd();
        }

        // 标题栏跟随浅色主题：系统处于深色模式时，白色内容配深色标题栏会很割裂。
        // （原版这里是 EnableDarkTitleBar，把 enabled 设成 1；本分支改浅色故设 0）
        private void ApplyLightTitleBar()
        {
            try
            {
                var handle = new WindowInteropHelper(this).Handle;
                var enabled = 0;   // 0 = 浅色标题栏
                if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
                    DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            }
            catch
            {
                // Older Windows versions keep the native title bar.
            }
        }

        private static void AddAt(Grid grid, UIElement element, int row)
        {
            Grid.SetRow(element, row);
            grid.Children.Add(element);
        }

        private static SolidColorBrush Brush(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
    }
}
