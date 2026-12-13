using System;
using System.Collections.Generic;
using System.Windows;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 全局字号缩放。
    ///
    /// 做法：把"字号/控件高度"写成 Application 级的 double 资源，界面上全部用
    /// DynamicResource 取值。改字号时只要改写这些资源的值，所有控件即刻跟着变，
    /// 不需要重建窗口，也不用遍历视觉树。
    ///
    /// 注意：文件列表是系统 Shell 视图自己的 HWND，字号不归我们管，
    /// 因此缩放只影响标签栏、工具栏、菜单、状态栏这些自绘部分。
    /// </summary>
    public static class Typography
    {
        public const double Small = 0.95;
        public const double Normal = 1.1;
        public const double Large = 1.25;
        public const double Huge = 1.4;

        /// <summary>基准字号（未缩放时的取值）。</summary>
        private static readonly KeyValuePair<string, double>[] FontBases =
        {
            new KeyValuePair<string, double>("FontSizeXs", 10.0),
            new KeyValuePair<string, double>("FontSizeXsPlus", 10.5),
            new KeyValuePair<string, double>("FontSizeSm", 11.0),
            new KeyValuePair<string, double>("FontSizeSmPlus", 11.5),
            new KeyValuePair<string, double>("FontSizeBase", 12.0),
            new KeyValuePair<string, double>("FontSizeBasePlus", 12.5),
            new KeyValuePair<string, double>("FontSizeLg", 13.0),
            new KeyValuePair<string, double>("FontSizeXl", 14.0),
            new KeyValuePair<string, double>("FontSizeXxl", 16.0)
        };

        /// <summary>基准控件高度。跟着字号一起放大，否则大字号会把文字挤掉。</summary>
        private static readonly KeyValuePair<string, double>[] MetricBases =
        {
            new KeyValuePair<string, double>("TabItemHeight", 30.0),
            new KeyValuePair<string, double>("ToolButtonWidth", 32.0),
            new KeyValuePair<string, double>("ToolButtonHeight", 30.0),
            new KeyValuePair<string, double>("FavoriteItemHeight", 26.0),
            new KeyValuePair<string, double>("NavItemHeight", 28.0),
            new KeyValuePair<string, double>("MenuItemHeight", 32.0),
            new KeyValuePair<string, double>("AddressBarHeight", 30.0),
            new KeyValuePair<string, double>("CaptionButtonWidth", 44.0),
            new KeyValuePair<string, double>("CaptionButtonHeight", 32.0)
        };

        public static double Scale { get; private set; }

        static Typography()
        {
            Scale = Normal;
        }

        /// <summary>把缩放系数写进 Application 资源；重复调用是安全的。</summary>
        public static void Apply(double scale)
        {
            if (scale < 0.6) scale = 0.6;
            if (scale > 2.0) scale = 2.0;

            Scale = scale;

            Application app = Application.Current;
            if (app == null) return;

            foreach (KeyValuePair<string, double> pair in FontBases)
            {
                app.Resources[pair.Key] = Round(pair.Value * scale);
            }

            foreach (KeyValuePair<string, double> pair in MetricBases)
            {
                app.Resources[pair.Key] = Round(pair.Value * scale);
            }
        }

        /// <summary>四舍五入到 0.5，避免出现 13.2000000001 这种值影响文字栅格化。</summary>
        private static double Round(double value)
        {
            return Math.Round(value * 2, MidpointRounding.AwayFromZero) / 2.0;
        }

        /// <summary>取按当前缩放换算后的字号，供代码创建的控件使用。</summary>
        public static double Size(string key)
        {
            double scale = Scale;
            foreach (KeyValuePair<string, double> pair in FontBases)
            {
                if (pair.Key == key) return Round(pair.Value * scale);
            }
            return Round(12.0 * scale);
        }

        public static string DescribeScale(double scale)
        {
            if (Math.Abs(scale - Small) < 0.01) return "小";
            if (Math.Abs(scale - Large) < 0.01) return "大";
            if (Math.Abs(scale - Huge) < 0.01) return "特大";
            return "标准";
        }

        /// <summary>老配置里没有这个字段时按"标准"处理。</summary>
        public static double Normalize(double value)
        {
            if (value <= 0.0) return Normal;
            if (value < 0.6) return 0.6;
            if (value > 2.0) return 2.0;
            return value;
        }
    }
}
