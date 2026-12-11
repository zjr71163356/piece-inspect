using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace MotionVision;

public partial class MainWindow : Window
{
    private readonly StationViewModel viewModel;
    private readonly Dictionary<string, TranslateTransform3D> transforms = [];
    private readonly Model3DGroup markers = new();
    private readonly PerspectiveCamera camera = new();
    private Point? lastPointer;
    private double azimuth = -115, elevation = 24, distance = 1100;

    public MainWindow(StationViewModel? station = null)
    {
        viewModel = station ?? new StationViewModel(null, null,
            Environment.GetEnvironmentVariable("MOTIONVISION_SQL_CONNECTION_STRING"));
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => viewModel.Close();
        Scene.Camera = camera;
        var root = new Model3DGroup();
        root.Children.Add(new AmbientLight(Color.FromRgb(130,140,150)));
        root.Children.Add(new DirectionalLight(Colors.White,new(-1,1,-2)));
        root.Children.Add(new DirectionalLight(Color.FromRgb(110,130,150),new(1,-1,-1)));
        var meshData = JsonSerializer.Deserialize<Dictionary<string,CadPart>>(File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory,"Assets","machine.json")))
            ?? throw new InvalidDataException("CAD 网格为空。");
        foreach (var part in meshData.Values)
        {
            var mesh = new MeshGeometry3D();
            foreach (var triangle in part.triangles)
            {
                // Duplicate vertices at triangle boundaries to retain crisp mechanical edges.
                foreach (int index in triangle)
                {
                    var vertex = part.vertices[index];
                    mesh.Positions.Add(new(vertex[0],vertex[1],vertex[2]));
                    mesh.TriangleIndices.Add(mesh.TriangleIndices.Count);
                }
            }
            mesh.Freeze();
            if (!transforms.TryGetValue(part.group,out var transform))
                transforms[part.group] = transform = new();
            var color = part.group switch
            {
                "XMotion" => Color.FromRgb(79,142,191),
                "YMotion" => Color.FromRgb(61,159,145),
                "ZMotion" => Color.FromRgb(224,157,73),
                _ => Color.FromRgb(142,155,166)
            };
            var material = new DiffuseMaterial(new SolidColorBrush(color));
            material.Freeze();
            root.Children.Add(new GeometryModel3D(mesh,material) { BackMaterial = material, Transform = transform });
        }
        root.Children.Add(markers);
        Scene.Children.Add(new ModelVisual3D { Content = root });
        viewModel.Motion.PositionChanged += UpdateMotion;
        viewModel.Inspected += ShowInspection;
        viewModel.ReplayInspected += ShowOverlay2D;
        viewModel.InspectionSequenceStarted += markers.Children.Clear;
        viewModel.ClearImageOverlay += Overlay.Children.Clear;
        UpdateCamera();
    }

    private void UpdateMotion(Pose pose)
    {
        foreach (var (group, transform) in transforms)
        {
            transform.OffsetX = group is "XMotion" or "ZMotion" ? pose.X-100 : 0;
            transform.OffsetY = group == "YMotion" ? pose.Y-75 : 0;
            transform.OffsetZ = group == "ZMotion" ? 25-pose.Z : 0;
        }
    }

    private void ShowInspection(GrayFrame frame, Inspection inspection)
    {
        ShowOverlay2D(frame, inspection);
        if (frame.ExpectedHoles is null) return;
        foreach (var defect in inspection.Defects)
        {
            var point = Vision.ToWorkpiece(frame, defect.Pixel);
            // The mark uses the acquisition pose and follows subsequent table travel.
            var dot = new MeshGeometry3D { Positions = new Point3DCollection(new[] { new Point3D(-5,-5,79),new(5,-5,79),new(5,5,79),new(-5,5,79) }), TriangleIndices = new Int32Collection([0,1,2,0,2,3]) };
            var material = new DiffuseMaterial(Brushes.OrangeRed);
            var transform = new Transform3DGroup();
            transform.Children.Add(new TranslateTransform3D(point.X,point.Y,0));
            transform.Children.Add(transforms["YMotion"]);
            markers.Children.Add(new GeometryModel3D(dot,material) { BackMaterial = material, Transform = transform });
            if (markers.Children.Count > 100) markers.Children.RemoveAt(0);
        }
    }

    private void ShowOverlay2D(GrayFrame frame, Inspection inspection)
    {
        Overlay.Children.Clear();
        foreach (var hole in inspection.Holes)
        {
            double diameter = 2 * Math.Sqrt(hole.Area / Math.PI);
            var outline = new Ellipse { Width = diameter*420/frame.Width, Height = diameter*320/frame.Height, Stroke = Brushes.LimeGreen, StrokeThickness = 2 };
            Canvas.SetLeft(outline,hole.X*420/frame.Width-outline.Width/2);
            Canvas.SetTop(outline,hole.Y*320/frame.Height-outline.Height/2);
            Overlay.Children.Add(outline);
        }
        var label = new TextBlock { Text = inspection.Passed ? "OK" : "NG", FontSize = 25, FontWeight = FontWeights.Bold,
            Background = Brushes.Black, Foreground = inspection.Passed ? Brushes.LimeGreen : Brushes.OrangeRed };
        Canvas.SetLeft(label,10); Canvas.SetTop(label,10); Overlay.Children.Add(label);
        foreach (var defect in inspection.Defects)
        {
            var mark = new TextBlock { Text = "×", FontSize = 25, FontWeight = FontWeights.Bold,
                Foreground = Brushes.OrangeRed, ToolTip = defect.Kind };
            Canvas.SetLeft(mark,defect.Pixel.X*420/frame.Width-9);
            Canvas.SetTop(mark,defect.Pixel.Y*320/frame.Height-17);
            Overlay.Children.Add(mark);
        }
    }

    private void UpdateCamera()
    {
        double a = azimuth*Math.PI/180, e = elevation*Math.PI/180;
        var target = new Point3D(0,30,210);
        var offset = new Vector3D(distance*Math.Cos(e)*Math.Cos(a),distance*Math.Cos(e)*Math.Sin(a),distance*Math.Sin(e));
        camera.Position = target+offset;
        camera.LookDirection = -offset;
        camera.UpDirection = new(0,0,1);
        camera.FieldOfView = 43; camera.NearPlaneDistance = 1; camera.FarPlaneDistance = 10000;
    }

    private void StartOrbit(object sender, MouseButtonEventArgs e) { lastPointer = e.GetPosition(Scene); Scene.CaptureMouse(); }
    private void EndOrbit(object sender, MouseButtonEventArgs e) { lastPointer = null; Scene.ReleaseMouseCapture(); }
    private void Orbit(object sender, MouseEventArgs e)
    {
        if (lastPointer is not Point previous || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(Scene); azimuth -= (point.X-previous.X)*0.4;
        elevation = Math.Clamp(elevation+(point.Y-previous.Y)*0.4,-80,80);
        lastPointer = point; UpdateCamera();
    }
    private void Zoom(object sender, MouseWheelEventArgs e) { distance = Math.Clamp(distance*Math.Pow(0.9,e.Delta/120.0),300,3500); UpdateCamera(); }
    private void ResetView(object sender, RoutedEventArgs e) { azimuth = -115; elevation = 24; distance = 1100; UpdateCamera(); }
    private record CadPart(string group, double[][] vertices, int[][] triangles);
}
