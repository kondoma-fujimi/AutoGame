using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using Window = System.Windows.Window;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// 地図画像（map_clickable.png）をクリックして、そらをとぶの目的地を選ぶ画面。
    /// クリックした点は近くの印（ポケセン・羽根）に合わせ、どのエリアかを判定する。
    /// 名前の候補は地点一覧（SVそらをとぶ地点一覧.md）のそのエリアの地点。
    /// </summary>
    public partial class ReferenceMapPickerWindow : Window
    {
        // クリックした点からこの距離（地図画像の px）以内に印があれば、その印の中心に合わせる。
        private const double SnapRadius = 10;

        private readonly MapReference _reference;
        private readonly IReadOnlyList<MapDestination> _destinations;
        private Point2d? _selected;

        public ReferenceMapPickerWindow(MapReference reference, IReadOnlyList<MapDestination> destinations, string? initialName)
        {
            _reference = reference;
            _destinations = destinations;
            InitializeComponent();

            BitmapSource bitmap = reference.Image.ToBitmapSource();
            bitmap.Freeze();
            MapImage.Source = bitmap;
            // 画素と同じ大きさで表示する（画像の DPI に左右されないよう、大きさを決めておく）。
            MapHost.Width = reference.Width;
            MapHost.Height = reference.Height;
            MarkerCanvas.Width = reference.Width;
            MarkerCanvas.Height = reference.Height;

            NameComboBox.Text = initialName ?? string.Empty;
            MapDestination? initial = destinations.FirstOrDefault(destination => destination.Name == initialName && destination.HasReferencePosition);
            if (initial is not null)
            {
                Select(new Point2d(initial.ReferenceX!.Value, initial.ReferenceY!.Value), snap: false, keepName: true);
            }

            DrawMarkers();
        }

        /// <summary>選んだ名前。</summary>
        public string DestinationName => NameComboBox.Text.Trim();

        /// <summary>選んだ場所（地図画像の座標）。</summary>
        public Point2d? SelectedPosition => _selected;

        /// <summary>選んだ場所のエリア名。</summary>
        public string? SelectedArea { get; private set; }

        private void MapHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            System.Windows.Point point = e.GetPosition(MapHost);
            double x = point.X * _reference.Width / Math.Max(1, MapHost.ActualWidth);
            double y = point.Y * _reference.Height / Math.Max(1, MapHost.ActualHeight);
            Select(new Point2d(x, y), snap: true, keepName: false);
        }

        private void Select(Point2d clicked, bool snap, bool keepName)
        {
            Point2d position = clicked;
            string snapText = "印から離れているので、クリックした点をそのまま使います。";
            if (snap && _reference.NearestIcon(clicked, SnapRadius) is { } icon)
            {
                position = icon.Center;
                snapText = $"近くの{(icon.Kind == "pokecenter" ? "ポケセン" : "羽根")}の印に合わせました。";
            }
            else if (!snap)
            {
                snapText = "登録済みの位置です。";
            }

            _selected = position;
            SelectedArea = _reference.AreaAt(position.X, position.Y);
            PositionText.Text = $"地図画像の ({position.X:F0}, {position.Y:F0})。{snapText}";
            AreaText.Text = SelectedArea ?? "分かりません（境界線から離れた所をクリックしてください）";

            List<MapReferencePoint> points = SelectedArea is null ? new List<MapReferencePoint>() : _reference.PointsIn(SelectedArea).ToList();
            string typed = NameComboBox.Text;
            NameComboBox.ItemsSource = points.Select(point => point.Name).ToList();
            if (keepName || points.All(point => point.Name != typed))
            {
                NameComboBox.Text = typed;
            }

            AreaPointsText.Text = points.Count == 0
                ? "（一覧にこのエリアの地点はありません）"
                : string.Join("\n", points.Select(point => $"・{point.Name}（{point.Kind}）{point.Note}"));
            OkButton.IsEnabled = true;
            DrawMarkers();
        }

        private void NameComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (NameComboBox.SelectedItem is not string name || SelectedArea is null)
            {
                NoteText.Text = string.Empty;
                return;
            }

            MapReferencePoint? point = _reference.PointsIn(SelectedArea).FirstOrDefault(item => item.Name == name);
            NoteText.Text = point is null ? string.Empty : $"{point.Kind}: {point.Note}";
        }

        private void DrawMarkers()
        {
            MarkerCanvas.Children.Clear();
            foreach (MapDestination destination in _destinations.Where(destination => destination.HasReferencePosition))
            {
                AddMarker(new Point2d(destination.ReferenceX!.Value, destination.ReferenceY!.Value), Brushes.DodgerBlue, destination.Name);
            }

            if (_selected is Point2d selected)
            {
                AddMarker(selected, Brushes.Red, null);
            }
        }

        private void AddMarker(Point2d position, Brush brush, string? label)
        {
            const double size = 18;
            var ellipse = new Ellipse { Width = size, Height = size, Stroke = brush, StrokeThickness = 3 };
            Canvas.SetLeft(ellipse, position.X - size / 2);
            Canvas.SetTop(ellipse, position.Y - size / 2);
            MarkerCanvas.Children.Add(ellipse);
            if (string.IsNullOrEmpty(label))
            {
                return;
            }

            var text = new TextBlock
            {
                Text = label,
                Foreground = Brushes.White,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(170, 0, 70, 160)),
                FontSize = 11,
                Padding = new Thickness(2, 0, 2, 0)
            };
            Canvas.SetLeft(text, position.X + size / 2);
            Canvas.SetTop(text, position.Y - size / 2 - 4);
            MarkerCanvas.Children.Add(text);
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selected is null)
            {
                MessageBox.Show(this, "地図画像をクリックして場所を選んでください。", "目的地", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (DestinationName.Length == 0)
            {
                MessageBox.Show(this, "名前を選ぶか入れてください。", "目的地", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            DialogResult = true;
        }
    }
}
