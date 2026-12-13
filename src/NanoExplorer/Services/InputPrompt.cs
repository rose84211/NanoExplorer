using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 极简单行输入框。WPF 没有自带 InputBox，为了"重命名收藏"这种一个字段的
    /// 场景引入 WinForms 又不值得（会多带一个程序集），所以这里用纯 WPF 拼一个。
    /// 配色跟随当前主题资源，视觉上和主窗口是一套。
    /// </summary>
    internal static class InputPrompt
    {
        public static string Show(Window owner, string title, string label, string initialValue)
        {
            var window = new Window
            {
                Title = title,
                Width = 380,
                SizeToContent = SizeToContent.Height,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = owner == null
                    ? WindowStartupLocation.CenterScreen
                    : WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                Background = Brushes.Transparent,
                AllowsTransparency = true
            };

            if (owner != null) window.Owner = owner;

            var chrome = new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0)
            };
            WindowChrome.SetWindowChrome(window, chrome);

            var root = new Border
            {
                Margin = new Thickness(12),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(18, 14, 18, 14)
            };
            root.SetResourceReference(Border.BackgroundProperty, "MenuBackground");
            root.SetResourceReference(Border.BorderBrushProperty, "BorderSoft");

            var panel = new StackPanel();

            var heading = new TextBlock
            {
                Text = string.IsNullOrEmpty(title) ? "请输入" : title,
                FontSize = Typography.Size("FontSizeLg"),
                FontWeight = FontWeights.SemiBold
            };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            panel.Children.Add(heading);

            if (!string.IsNullOrEmpty(label))
            {
                var hint = new TextBlock
                {
                    Text = label,
                    FontSize = Typography.Size("FontSizeSmPlus"),
                    Margin = new Thickness(0, 6, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                panel.Children.Add(hint);
            }

            var input = new TextBox
            {
                Text = initialValue ?? string.Empty,
                Height = 32,
                Margin = new Thickness(0, 12, 0, 0),
                Padding = new Thickness(9, 0, 9, 0),
                FontSize = Typography.Size("FontSizeBasePlus"),
                BorderThickness = new Thickness(1),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            input.SetResourceReference(TextBox.BackgroundProperty, "AddressBackground");
            input.SetResourceReference(TextBox.ForegroundProperty, "TextPrimary");
            input.SetResourceReference(TextBox.BorderBrushProperty, "AddressBorder");
            input.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimary");
            panel.Children.Add(input);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0)
            };

            string result = null;

            Button MakeButton(string text, bool primary, Action onClick)
            {
                var button = new Button
                {
                    Content = text,
                    Height = 30,
                    MinWidth = 78,
                    Margin = new Thickness(8, 0, 0, 0),
                    FontSize = Typography.Size("FontSizeBasePlus"),
                    Cursor = Cursors.Hand
                };
                button.SetResourceReference(Button.ForegroundProperty,
                    primary ? "TabActiveForeground" : "TextPrimary");

                var borderColor = primary ? "AccentBrush" : "BorderSoft";
                var background = primary ? "AccentBrush" : "AddressBackground";

                button.Template = BuildButtonTemplate(background, borderColor);
                button.Click += (s, e) => onClick();
                return button;
            }

            buttons.Children.Add(MakeButton("取消", false, () => window.DialogResult = false));
            buttons.Children.Add(MakeButton("确定", true, () =>
            {
                result = input.Text;
                window.DialogResult = true;
            }));

            panel.Children.Add(buttons);
            root.Child = panel;
            window.Content = root;

            // 回车确定、Esc 取消——输入框类窗口的两个必备约定。
            input.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    result = input.Text;
                    window.DialogResult = true;
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    window.DialogResult = false;
                    e.Handled = true;
                }
            };

            window.Loaded += (s, e) =>
            {
                input.Focus();
                input.SelectAll();
            };

            bool? ok = window.ShowDialog();
            return ok == true ? result : null;
        }

        private static ControlTemplate BuildButtonTemplate(string backgroundKey, string borderKey)
        {
            var template = new ControlTemplate(typeof(Button));

            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetResourceReference(Border.BackgroundProperty, backgroundKey);
            border.SetResourceReference(Border.BorderBrushProperty, borderKey);
            border.SetValue(Border.NameProperty, "Bd");

            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);

            border.AppendChild(presenter);
            template.VisualTree = border;

            return template;
        }
    }
}
