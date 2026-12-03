using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskBox
{
    public class GuideLine
    {
        public double X1;
        public double Y1;
        public double X2;
        public double Y2;
        public bool IsGap;
        public string Label;
    }

    public class SnapResult
    {
        public double Left;
        public double Top;
        public double Width;
        public double Height;
        public bool SnappedX;
        public bool SnappedY;
        public List<GuideLine> Guides;

        public SnapResult()
        {
            Guides = new List<GuideLine>();
        }
    }

    /// <summary>
    /// Transparent, click-through overlay that renders glowing alignment lines
    /// and spacing ruler pills (e.g. "20px") while dragging or resizing a fence.
    /// </summary>
    public class AlignmentOverlay : Window
    {
        private readonly Canvas _canvas;

        public AlignmentOverlay()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            IsHitTestVisible = false;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            _canvas = new Canvas();
            _canvas.IsHitTestVisible = false;
            Content = _canvas;

            SourceInitialized += OnSourceInitialized;
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLong(
                hwnd,
                NativeMethods.GWL_EXSTYLE,
                ex | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE);
        }

        public void ShowGuides(List<GuideLine> guides)
        {
            if (guides == null || guides.Count == 0)
            {
                HideGuides();
                return;
            }

            double vx = SystemParameters.VirtualScreenLeft;
            double vy = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth;
            double vh = SystemParameters.VirtualScreenHeight;

            if (Left != vx) Left = vx;
            if (Top != vy) Top = vy;
            if (Width != vw) Width = vw;
            if (Height != vh) Height = vh;

            _canvas.Children.Clear();

            SolidColorBrush alignLineBrush = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255));
            SolidColorBrush alignGlowBrush = new SolidColorBrush(Color.FromArgb(140, 56, 189, 248));
            SolidColorBrush gapLineBrush = new SolidColorBrush(Color.FromArgb(245, 56, 189, 248));
            DoubleCollection dash = new DoubleCollection(new double[] { 4, 3 });

            foreach (GuideLine g in guides)
            {
                double x1 = g.X1 - vx;
                double y1 = g.Y1 - vy;
                double x2 = g.X2 - vx;
                double y2 = g.Y2 - vy;

                if (!g.IsGap)
                {
                    // Soft cyan halo + crisp white dashed alignment guide
                    Line glow = new Line
                    {
                        X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                        Stroke = alignGlowBrush,
                        StrokeThickness = 3.0
                    };
                    _canvas.Children.Add(glow);

                    Line line = new Line
                    {
                        X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                        Stroke = alignLineBrush,
                        StrokeThickness = 1.2,
                        StrokeDashArray = dash
                    };
                    _canvas.Children.Add(line);
                }
                else
                {
                    // Spacing ruler line with end caps + crisp distance pill ("20px")
                    Line line = new Line
                    {
                        X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                        Stroke = gapLineBrush,
                        StrokeThickness = 1.6
                    };
                    _canvas.Children.Add(line);

                    bool isVertical = Math.Abs(x1 - x2) < 1.0;
                    if (isVertical)
                    {
                        _canvas.Children.Add(new Line { X1 = x1 - 5, Y1 = y1, X2 = x1 + 5, Y2 = y1, Stroke = gapLineBrush, StrokeThickness = 1.6 });
                        _canvas.Children.Add(new Line { X1 = x2 - 5, Y1 = y2, X2 = x2 + 5, Y2 = y2, Stroke = gapLineBrush, StrokeThickness = 1.6 });
                    }
                    else
                    {
                        _canvas.Children.Add(new Line { X1 = x1, Y1 = y1 - 5, X2 = x1, Y2 = y1 + 5, Stroke = gapLineBrush, StrokeThickness = 1.6 });
                        _canvas.Children.Add(new Line { X1 = x2, Y1 = y2 - 5, X2 = x2, Y2 = y2 + 5, Stroke = gapLineBrush, StrokeThickness = 1.6 });
                    }

                    if (!string.IsNullOrEmpty(g.Label))
                    {
                        Border pill = new Border
                        {
                            CornerRadius = new CornerRadius(6),
                            Background = new SolidColorBrush(Color.FromArgb(235, 37, 99, 235)),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(210, 255, 255, 255)),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(6, 2, 6, 2)
                        };
                        TextBlock txt = new TextBlock
                        {
                            Text = g.Label,
                            Foreground = Brushes.White,
                            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                            FontSize = 11,
                            FontWeight = FontWeights.SemiBold
                        };
                        pill.Child = txt;
                        pill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Size sz = pill.DesiredSize;

                        double mx = (x1 + x2) / 2.0 - sz.Width / 2.0;
                        double my = (y1 + y2) / 2.0 - sz.Height / 2.0;
                        if (isVertical) mx += 26;
                        else my -= 18;

                        Canvas.SetLeft(pill, mx);
                        Canvas.SetTop(pill, my);
                        _canvas.Children.Add(pill);
                    }
                }
            }

            if (Visibility != Visibility.Visible)
            {
                Show();
            }
        }

        public void HideGuides()
        {
            _canvas.Children.Clear();
            if (Visibility == Visibility.Visible)
            {
                Hide();
            }
        }
    }
}
