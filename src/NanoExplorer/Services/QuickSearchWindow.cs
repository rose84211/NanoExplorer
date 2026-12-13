using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace NanoExplorer.Services
{
    /// <summary>
    /// Ctrl+G：在当前目录里快速找东西 / 直接跳一个路径。
    ///
    /// 为什么自己做：Listary 的 Ctrl+G 只认它写死的几个文件管理器（靠前台窗口
    /// 类名 + 地址栏控件），本程序的窗口类是 WPF 的 HwndWrapper[...]，它第一步
    /// 就把我们跳过了——实测它的历史库对我们的导航零记录。既然取不到，就把
    /// "输入几个字、回车进目录"这件事做在程序里，不依赖任何外部工具。
    ///
    /// 视觉上刻意做成一个"悬浮小面板"（无边框、贴主窗口顶部居中、失去焦点即关），
    /// 和资源管理器/Listary 的肌肉记忆一致：按快捷键、打几个字、回车、消失。
    /// </summary>
    internal sealed class QuickSearchWindow : Window
    {
        /// <summary>最多同时列出多少行。再多眼睛也跟不上，还会把小面板撑得过头。</summary>
        private const int MaxVisibleRows = 9;

        private static QuickSearchWindow _openInstance;

        /// <summary>面板是否已经开着（快捷键据此避免重复弹）。</summary>
        public static bool IsOpen
        {
            get { return _openInstance != null; }
        }

        private readonly string _directory;
        private readonly TextBox _input;
        private readonly StackPanel _list;
        private readonly TextBlock _emptyHint;
        private readonly TextBlock _countText;
        private readonly List<Border> _rowVisuals = new List<Border>();

        private List<QuickSearchEntry> _entries = new List<QuickSearchEntry>();
        private List<QuickSearchEntry> _rows = new List<QuickSearchEntry>();
        private int _selected;
        private bool _loading = true;
        private bool _closing;
        private int _shownAt;
        private QuickSearchResult _result;
        private TextBlock _placeholder;

        private QuickSearchWindow(string directory)
        {
            _directory = directory ?? string.Empty;

            Title = "快速跳转";
            Width = 620;
            SizeToContent = SizeToContent.Height;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            ShowInTaskbar = false;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
            FontFamily = SystemFonts.MessageFontFamily;

            var chrome = new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0)
            };
            WindowChrome.SetWindowChrome(this, chrome);

            var root = new Border
            {
                Margin = new Thickness(14),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 10, 14, 10)
            };
            root.SetResourceReference(Border.BackgroundProperty, "MenuBackground");
            root.SetResourceReference(Border.BorderBrushProperty, "BorderSoft");

            var panel = new StackPanel();

            // 当前目录：让用户随时知道"这是在这个文件夹里找"，而不是全盘
            var location = new TextBlock
            {
                Text = string.IsNullOrEmpty(_directory) ? "当前位置" : _directory,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = Typography.Size("FontSizeSmPlus"),
                Margin = new Thickness(2, 0, 2, 2)
            };
            location.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            panel.Children.Add(location);

            _input = new TextBox
            {
                Height = 34,
                Padding = new Thickness(2, 0, 2, 0),
                FontSize = Typography.Size("FontSizeXxl"),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _input.SetResourceReference(TextBox.ForegroundProperty, "TextPrimary");
            _input.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimary");
            _input.TextChanged += (s, e) =>
            {
                UpdatePlaceholder();
                Rebuild();
            };
            _input.PreviewKeyDown += Input_PreviewKeyDown;

            // 空框时给一句"能干什么"。WPF 的 TextBox 没有占位符，自己叠一层。
            _placeholder = new TextBlock
            {
                Text = "输入名称筛选，或粘贴完整路径后回车",
                FontSize = Typography.Size("FontSizeXxl"),
                Margin = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _placeholder.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

            var inputLayer = new Grid();
            inputLayer.Children.Add(_input);
            inputLayer.Children.Add(_placeholder);
            panel.Children.Add(inputLayer);

            var divider = new Border
            {
                Height = 1,
                Margin = new Thickness(0, 6, 0, 6)
            };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderSoft");
            panel.Children.Add(divider);

            _list = new StackPanel();
            panel.Children.Add(_list);

            _emptyHint = new TextBlock
            {
                Text = "正在读取当前目录…",
                FontSize = Typography.Size("FontSizeBasePlus"),
                Margin = new Thickness(10, 8, 10, 8),
                Visibility = Visibility.Collapsed
            };
            _emptyHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            panel.Children.Add(_emptyHint);

            var footer = new Grid { Margin = new Thickness(2, 8, 2, 0) };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var hint = new TextBlock
            {
                Text = "↑↓ 选择    Enter 打开    Esc 关闭",
                FontSize = Typography.Size("FontSizeXsPlus")
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            footer.Children.Add(hint);

            _countText = new TextBlock
            {
                Text = string.Empty,
                FontSize = Typography.Size("FontSizeXsPlus"),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            _countText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            Grid.SetColumn(_countText, 1);
            footer.Children.Add(_countText);

            panel.Children.Add(footer);

            root.Child = panel;
            Content = root;

            Loaded += (s, e) =>
            {
                _shownAt = Environment.TickCount;
                _input.Focus();
                Activate();

                // 目录枚举放到后台：网络盘上"读目录"可能卡好几秒，
                // 面板本身必须立刻能用（用户可以直接输入完整路径回车）。
                Task.Run(() => QuickSearchIndex.Load(_directory))
                    .ContinueWith(task =>
                    {
                        List<QuickSearchEntry> loaded = task.Result;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            // 面板可能在读盘期间就被关掉了（用户直接按了 Esc）
                            if (_closing) return;
                            _entries = loaded;
                            _loading = false;
                            Rebuild();
                        }));
                    });
            };

            // 失焦即关：和 Listary 一样，点别处就当放弃。
            // 刚显示那一小会儿忽略（激活过程本身会抖一下），否则面板会一闪而过。
            //
            // 注意 _closing 这道闸：回车打开时是我们自己先 Close()，关窗过程中
            // 系统一定会发一次 WM_ACTIVATE/Deactivated，这里若再 Close() 一次，
            // WPF 会抛"在 Window 关闭时…无法调用 Close"（实测必现）。
            Deactivated += (s, e) =>
            {
                if (_closing) return;
                if (unchecked(Environment.TickCount - _shownAt) < 250) return;
                CloseOnce();
            };

            Rebuild();
            UpdatePlaceholder();
        }

        private void UpdatePlaceholder()
        {
            if (_placeholder == null) return;

            bool empty = string.IsNullOrEmpty(_input.Text);
            _placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>只关一次。重入的第二下直接忽略（见 Deactivated 里的说明）。</summary>
        private void CloseOnce()
        {
            if (_closing) return;
            _closing = true;
            Close();
        }

        /// <summary>弹面板。返回 null 表示用户取消。</summary>
        public static QuickSearchResult Prompt(Window owner, string currentDirectory)
        {
            if (_openInstance != null) return null;

            var window = new QuickSearchWindow(currentDirectory);
            _openInstance = window;

            try
            {
                if (owner != null) window.Owner = owner;

                // 位置必须在 Show 之前算好：等 Loaded 再挪会先在默认位置闪一下。
                window.PositionOverOwner();

                window.ShowDialog();
                return window._result;
            }
            finally
            {
                _openInstance = null;
            }
        }

        private void PositionOverOwner()
        {
            Window owner = Owner;
            if (owner == null || owner.WindowState == WindowState.Minimized) return;

            try
            {
                Rect area = SystemParameters.WorkArea;
                double ownerLeft = owner.Left;
                double ownerTop = owner.Top;
                double ownerWidth = owner.ActualWidth;
                double ownerHeight = owner.ActualHeight;

                double left = ownerLeft + (ownerWidth - Width) / 2;
                double top = ownerTop + Math.Min(120, ownerHeight * 0.16);

                // 别越出屏幕（主窗口贴着屏幕边缘时）
                if (left < area.Left + 8) left = area.Left + 8;
                if (left + Width > area.Right - 8) left = area.Right - Width - 8;
                if (top + 260 > area.Bottom) top = area.Bottom - 300;
                if (top < area.Top + 8) top = area.Top + 8;

                Left = left;
                Top = top;
            }
            catch (Exception)
            {
                // 拿不到主窗口位置就交给系统默认，功能不受影响
            }
        }

        private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Down:
                    MoveSelection(1);
                    e.Handled = true;
                    break;
                case Key.Up:
                    MoveSelection(-1);
                    e.Handled = true;
                    break;
                case Key.PageDown:
                    MoveSelection(MaxVisibleRows - 1);
                    e.Handled = true;
                    break;
                case Key.PageUp:
                    MoveSelection(-(MaxVisibleRows - 1));
                    e.Handled = true;
                    break;
                case Key.Enter:
                    if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) break;
                    OpenSelected();
                    e.Handled = true;
                    break;
                case Key.Escape:
                    CloseOnce();
                    e.Handled = true;
                    break;
            }
        }

        private void MoveSelection(int delta)
        {
            if (_rows.Count == 0) return;

            int next = _selected + delta;
            if (next < 0) next = 0;
            if (next > _rows.Count - 1) next = _rows.Count - 1;
            if (next == _selected) return;

            _selected = next;
            ApplyHighlight();
        }

        /// <summary>重建列表（输入、或后台读盘完成时调用）。</summary>
        private void Rebuild()
        {
            _list.Children.Clear();
            _rowVisuals.Clear();
            _rows = new List<QuickSearchEntry>();
            _selected = 0;

            string query = _input == null ? string.Empty : _input.Text;

            // 输入的是路径（C:\... / \\服务器\共享 / .. / ~）时，第一行就是"跳到这儿"
            string pathCandidate = QuickSearchIndex.ResolvePathQuery(query, _directory);
            if (!string.IsNullOrEmpty(pathCandidate))
            {
                _rows.Add(new QuickSearchEntry
                {
                    Name = pathCandidate,
                    FullPath = pathCandidate,
                    IsDirectory = Directory.Exists(pathCandidate),
                    IsPathRow = true
                });
            }

            if (_loading && _entries.Count == 0)
            {
                _emptyHint.Text = "正在读取当前目录…";
                _emptyHint.Visibility = Visibility.Visible;
                _countText.Text = string.Empty;
                return;
            }

            int slots = MaxVisibleRows - _rows.Count;
            List<QuickSearchEntry> matched = slots > 0
                ? QuickSearchIndex.Filter(_entries, query, slots)
                : new List<QuickSearchEntry>();

            _rows.AddRange(matched);

            if (_rows.Count == 0)
            {
                _emptyHint.Text = string.IsNullOrEmpty(query)
                    ? "这个目录里没有可打开的项目"
                    : "没有匹配的项目 —— 可以直接输入完整路径后回车";
                _emptyHint.Visibility = Visibility.Visible;
            }
            else
            {
                _emptyHint.Visibility = Visibility.Collapsed;
            }

            _countText.Text = _rows.Count == 0
                ? string.Empty
                : !string.IsNullOrEmpty(query) && matched.Count >= Math.Max(1, slots)
                    ? "匹配项较多，继续输入可缩小范围"
                    : _rows.Count + " 项";

            for (int i = 0; i < _rows.Count; i++)
            {
                Border row = BuildRow(_rows[i], i);
                _list.Children.Add(row);
                _rowVisuals.Add(row);
            }

            // 每次重建都从第一行重新开始选：用户刚改了关键词，光标理应落在最像的那个上
            if (_selected > _rows.Count - 1) _selected = Math.Max(0, _rows.Count - 1);
            ApplyHighlight();
        }

        private Border BuildRow(QuickSearchEntry entry, int index)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 1, 0, 1),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = entry.Name,
                FontSize = Typography.Size("FontSizeXl"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            grid.Children.Add(name);

            var tag = new TextBlock
            {
                Text = entry.IsPathRow
                    ? "跳转"
                    : entry.IsDirectory
                        ? "文件夹"
                        : ExtensionLabel(entry.Name),
                FontSize = Typography.Size("FontSizeSmPlus"),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            tag.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            Grid.SetColumn(tag, 1);
            grid.Children.Add(tag);

            row.Child = grid;

            int captured = index;
            row.MouseLeftButtonDown += (s, e) =>
            {
                _selected = captured;
                ApplyHighlight();
            };
            row.MouseLeftButtonUp += (s, e) =>
            {
                _selected = captured;
                OpenSelected();
            };
            row.MouseEnter += (s, e) =>
            {
                if (_selected == captured) return;
                _selected = captured;
                ApplyHighlight();
            };

            return row;
        }

        private void ApplyHighlight()
        {
            Brush selectedBrush = TryFindResource("AccentSoftBrush") as Brush;
            Brush hoverBrush = TryFindResource("ControlHover") as Brush;

            for (int i = 0; i < _rowVisuals.Count; i++)
            {
                bool isSelected = i == _selected;
                _rowVisuals[i].Background = isSelected
                    ? (selectedBrush ?? Brushes.LightBlue)
                    : Brushes.Transparent;

                // 没选中但鼠标在上面时给一层很淡的底色，避免"鼠标明明在这行却像没反应"
                if (!isSelected && _rowVisuals[i].IsMouseOver && hoverBrush != null)
                {
                    _rowVisuals[i].Background = hoverBrush;
                }
            }

            // 选中行不该被小面板裁掉（键盘移动时）
            if (_selected >= 0 && _selected < _rowVisuals.Count)
            {
                _rowVisuals[_selected].BringIntoView();
            }
        }

        private void OpenSelected()
        {
            if (_rows.Count == 0) return;

            int index = Math.Min(Math.Max(_selected, 0), _rows.Count - 1);
            QuickSearchEntry entry = _rows[index];

            _result = new QuickSearchResult
            {
                Path = entry.FullPath,
                IsDirectory = entry.IsDirectory
            };

            CloseOnce();
        }

        private static string ExtensionLabel(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return string.Empty;

            string ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext) || ext.Length <= 1) return string.Empty;

            return ext.Substring(1).ToUpperInvariant();
        }
    }
}
