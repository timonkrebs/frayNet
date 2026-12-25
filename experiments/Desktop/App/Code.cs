global using Button = System.Windows.Controls.Button; global using Point = System.Windows.Point; global using Size = System.Windows.Size; global using Color = System.Drawing.Color;
using System.Collections.ObjectModel; using System.ComponentModel; using System.Windows; using System.Windows.Media; using System.Windows.Threading;
namespace Desktop;
public partial class App : System.Windows.Application;
public partial class MainWindow : Window
{
    private int _clicks;
    public StockModel Model { get; } = new(3);
    public int Clicks => _clicks;
    public MainWindow() { InitializeComponent(); DataContext = Model; }
    private void OnTake(object sender, RoutedEventArgs e) { _clicks++; Model.TakeOne(); }
}
/// <summary>Has fields of types from WindowsBase.dll, and changes them.</summary>
public class Gauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(Gauge), new PropertyMetadata(0.0, (d, _) => ((Gauge)d)._changes++));
    private int _changes; private Point _last; private Rect _area; private readonly Point[] _points = new Point[2];
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public (int, Point, Rect) State => (_changes, _last, _area);
    protected override Size MeasureOverride(Size available) { _last = new Point(available.Width, available.Height); _points[1].X = _last.Y; _area = new Rect(_points[0], _points[1]); return new Size(10, _area.Width); }
    public void Raise(DispatcherPriority priority = DispatcherPriority.Background) { if (priority == DispatcherPriority.Background) Value++; }
}
/// <summary>The kind of class that is tested without a user interface.</summary>
public class StockModel(int count) : INotifyPropertyChanged
{
    private readonly object _gate = new(); private int _count = count;
    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<string> Log { get; } = new();
    public int Count { get { lock (_gate) return _count; } }
    public void TakeOne() { lock (_gate) { if (_count == 0) return; _count--; } PropertyChanged?.Invoke(this, new(nameof(Count))); }
    public void TakeOneOfTheLast() { if (Count > 0) lock (_gate) _count--; }
    public async Task LoadAsync(Func<Task<int>> load) { Log.Add("loading"); var more = await load(); lock (_gate) _count += more; Log.Add("loaded"); }
}
public class StockForm : Form
{
    private readonly Label _label = new() { Text = "?" }; private int _clicks; private System.Drawing.Point _place; private Color _color = Color.Red;
    public StockForm() { Controls.Add(_label); _label.Click += (_, _) => _clicks++; _place = _label.Location; _place.X++; _color = Color.FromArgb(_color.R, 1, 2); }
    public (string, int, int, int) State => (_label.Text, _clicks, _place.X, _color.G);
    public void Show(int count) { if (_label.InvokeRequired) _label.Invoke(() => Show(count)); else _label.Text = count.ToString(); }
}
