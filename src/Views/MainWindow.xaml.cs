using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace MotionVision;

public partial class MainWindow : Window
{
    private const double InfeedX = -215, InfeedY = -20;
    private const double OkBinX = 215, OkBinY = -85;
    private const double NgBinX = 215, NgBinY = 55;
    private const int MaxVisibleBinStack = 6;

    private readonly StationViewModel viewModel;
    private readonly Dictionary<string, TranslateTransform3D> transforms = [];
    private readonly Model3DGroup workpieceGroup = new();
    private readonly TranslateTransform3D workpieceTransform = new();
    private readonly Model3DGroup markers = new();
    private readonly Model3DGroup okBinStack = new();
    private readonly Model3DGroup ngBinStack = new();
    private GeometryModel3D? samplePlateModel;
    private bool workpieceInTransit;
    private int transferVersion;
    private readonly PerspectiveCamera camera = new();
    private Point? lastPointer;
    private double azimuth = -112, elevation = 28, distance = 1220;

    public MainWindow(StationViewModel? station = null)
    {
        viewModel = station ?? new StationViewModel(null, null,
            Environment.GetEnvironmentVariable("MOTIONVISION_SQL_CONNECTION_STRING"));
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => viewModel.Close();
        Scene.Camera = camera;
        var root = new Model3DGroup();
        root.Children.Add(new AmbientLight(Color.FromRgb(135, 142, 152)));
        root.Children.Add(new DirectionalLight(Colors.White, new(-1, 1, -2)));
        root.Children.Add(new DirectionalLight(Color.FromRgb(120, 130, 145), new(1, -1, -1)));

        var meshData = JsonSerializer.Deserialize<Dictionary<string, CadPart>>(File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "machine.json")))
            ?? throw new InvalidDataException("CAD 网格为空。");
        foreach (var (name, part) in meshData)
        {
            var mesh = new MeshGeometry3D();
            foreach (var triangle in part.triangles)
            {
                // Duplicate vertices at triangle boundaries to retain crisp mechanical edges.
                foreach (int index in triangle)
                {
                    var vertex = part.vertices[index];
                    mesh.Positions.Add(new(vertex[0], vertex[1], vertex[2]));
                    mesh.TriangleIndices.Add(mesh.TriangleIndices.Count);
                }
            }
            mesh.Freeze();
            if (!transforms.TryGetValue(part.group, out var transform))
                transforms[part.group] = transform = new();

            if (name == "Sample_plate")
            {
                var plateMaterial = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(226, 232, 240)));
                plateMaterial.Freeze();
                samplePlateModel = new GeometryModel3D(mesh, plateMaterial) { BackMaterial = plateMaterial };
                workpieceGroup.Children.Add(samplePlateModel);
                continue;
            }

            var color = part.group switch
            {
                "XMotion" => Color.FromRgb(79, 142, 191),
                "YMotion" => Color.FromRgb(61, 159, 145),
                "ZMotion" => Color.FromRgb(234, 132, 52),
                _ => Color.FromRgb(142, 155, 166)
            };
            var material = new DiffuseMaterial(new SolidColorBrush(color));
            material.Freeze();
            root.Children.Add(new GeometryModel3D(mesh, material) { BackMaterial = material, Transform = transform });
        }

        BuildLoadingAndSortingStations(root);
        workpieceGroup.Children.Add(markers);
        workpieceGroup.Transform = workpieceTransform;
        root.Children.Add(workpieceGroup);
        root.Children.Add(okBinStack);
        root.Children.Add(ngBinStack);

        Scene.Children.Add(new ModelVisual3D { Content = root });
        viewModel.Motion.PositionChanged += UpdateMotion;
        viewModel.Inspected += ShowInspection;
        viewModel.ReplayInspected += ShowOverlay2D;
        viewModel.InspectionSequenceStarted += markers.Children.Clear;
        viewModel.ClearImageOverlay += Overlay.Children.Clear;
        viewModel.WorkpieceLoading += AnimateWorkpieceLoad;
        viewModel.WorkpieceUnloading += AnimateWorkpieceUnload;
        viewModel.LotReset += ClearSortingBins;
        UpdateMotion(viewModel.Motion.Position);
        UpdateCamera();
    }

    private static void BuildLoadingAndSortingStations(Model3DGroup root)
    {
        var pedestalColor = Color.FromRgb(48, 54, 64);

        // Left infeed buffer magazine (X = -215, Y = -20)
        root.Children.Add(CreateBoxModel(InfeedX - 70, InfeedY - 55, 0, 140, 110, 63, pedestalColor));
        root.Children.Add(CreateBoxModel(InfeedX - 80, InfeedY - 60, 63, 160, 120, 10, Color.FromRgb(76, 86, 102)));
        // Waiting blank plates stacked on infeed tray
        root.Children.Add(CreateBoxModel(InfeedX - 68, InfeedY - 48, 73, 136, 96, 5, Color.FromRgb(203, 213, 225)));
        root.Children.Add(CreateBoxModel(InfeedX - 68, InfeedY - 48, 79, 136, 96, 5, Color.FromRgb(220, 228, 238)));

        // Right front OK green sorting bin (X = +215, Y = -85, open on -X side)
        AddSortingBin(root, OkBinX, OkBinY, pedestalColor, Color.FromRgb(16, 185, 129), Color.FromRgb(5, 150, 105));

        // Right back NG orange-red reject bin (X = +215, Y = +55, open on -X side)
        AddSortingBin(root, NgBinX, NgBinY, pedestalColor, Color.FromRgb(234, 88, 12), Color.FromRgb(194, 65, 12));
    }

    private static void AddSortingBin(Model3DGroup root, double centerX, double centerY, Color pedestal, Color bedColor, Color wallColor)
    {
        root.Children.Add(CreateBoxModel(centerX - 70, centerY - 55, 0, 140, 110, 63, pedestal));
        root.Children.Add(CreateBoxModel(centerX - 80, centerY - 60, 63, 160, 120, 10, bedColor));
        // Raised walls on +X, -Y, +Y edges (keep -X edge open for sliding entry from Y stage)
        root.Children.Add(CreateBoxModel(centerX + 74, centerY - 60, 73, 6, 120, 18, wallColor));
        root.Children.Add(CreateBoxModel(centerX - 80, centerY - 60, 73, 160, 6, 18, wallColor));
        root.Children.Add(CreateBoxModel(centerX - 80, centerY + 54, 73, 160, 6, 18, wallColor));
    }

    private static GeometryModel3D CreateBoxModel(double minX, double minY, double minZ, double sizeX, double sizeY, double sizeZ, Color color)
    {
        double maxX = minX + sizeX, maxY = minY + sizeY, maxZ = minZ + sizeZ;
        var mesh = new MeshGeometry3D();
        Point3D[] p =
        [
            new(minX, minY, minZ), new(maxX, minY, minZ), new(maxX, maxY, minZ), new(minX, maxY, minZ),
            new(minX, minY, maxZ), new(maxX, minY, maxZ), new(maxX, maxY, maxZ), new(minX, maxY, maxZ)
        ];
        int[][] faces =
        [
            [4, 5, 6, 7], // +Z top
            [0, 3, 2, 1], // -Z bottom
            [0, 1, 5, 4], // -Y front
            [2, 3, 7, 6], // +Y back
            [1, 2, 6, 5], // +X right
            [3, 0, 4, 7]  // -X left
        ];
        foreach (var f in faces)
        {
            int start = mesh.Positions.Count;
            foreach (int idx in f) mesh.Positions.Add(p[idx]);
            mesh.TriangleIndices.Add(start);
            mesh.TriangleIndices.Add(start + 1);
            mesh.TriangleIndices.Add(start + 2);
            mesh.TriangleIndices.Add(start);
            mesh.TriangleIndices.Add(start + 2);
            mesh.TriangleIndices.Add(start + 3);
        }
        mesh.Freeze();
        var material = new DiffuseMaterial(new SolidColorBrush(color));
        material.Freeze();
        return new GeometryModel3D(mesh, material) { BackMaterial = material };
    }

    private void ClearWorkpieceAnimations()
    {
        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetXProperty, null);
        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetYProperty, null);
        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetZProperty, null);
    }

    private void EnsureSamplePlateAttached(bool visible)
    {
        if (samplePlateModel is null) return;
        bool contains = workpieceGroup.Children.Contains(samplePlateModel);
        if (visible && !contains) workpieceGroup.Children.Insert(0, samplePlateModel);
        else if (!visible && contains) workpieceGroup.Children.Remove(samplePlateModel);
    }

    private void AnimateWorkpieceLoad()
    {
        int version = ++transferVersion;
        workpieceInTransit = true;
        ClearWorkpieceAnimations();
        markers.Children.Clear();
        EnsureSamplePlateAttached(true);

        double targetY = viewModel.Motion.Position.Y - 75;
        var duration = new Duration(TimeSpan.FromMilliseconds(340));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var animX = new DoubleAnimation(InfeedX, 0, duration) { EasingFunction = ease };
        var animY = new DoubleAnimation(InfeedY, targetY, duration) { EasingFunction = ease };
        var animZ = new DoubleAnimationUsingKeyFrames { Duration = duration };
        animZ.KeyFrames.Add(new EasingDoubleKeyFrame(26, KeyTime.FromPercent(0.0)));
        animZ.KeyFrames.Add(new EasingDoubleKeyFrame(22, KeyTime.FromPercent(0.65), ease));
        animZ.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1.0), ease));

        animX.Completed += (_, _) =>
        {
            if (version != transferVersion) return;
            ClearWorkpieceAnimations();
            workpieceInTransit = false;
            workpieceTransform.OffsetX = 0;
            workpieceTransform.OffsetY = viewModel.Motion.Position.Y - 75;
            workpieceTransform.OffsetZ = 0;
        };

        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetXProperty, animX);
        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetYProperty, animY);
        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetZProperty, animZ);
    }

    private void AnimateWorkpieceUnload(bool? passed)
    {
        int version = ++transferVersion;
        workpieceInTransit = true;
        ClearWorkpieceAnimations();
        EnsureSamplePlateAttached(true);

        double startX = workpieceTransform.OffsetX;
        double startY = viewModel.Motion.Position.Y - 75;
        (double targetX, double targetY) = passed switch
        {
            true => (OkBinX, OkBinY),
            false => (NgBinX, NgBinY),
            null => (InfeedX, InfeedY)
        };

        var duration = new Duration(TimeSpan.FromMilliseconds(380));
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var animX = new DoubleAnimation(startX, targetX, duration) { EasingFunction = ease };
        var animY = new DoubleAnimation(startY, targetY, duration) { EasingFunction = ease };
        var animZ = new DoubleAnimationUsingKeyFrames { Duration = duration };
        animZ.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(0.0)));
        animZ.KeyFrames.Add(new EasingDoubleKeyFrame(24, KeyTime.FromPercent(0.5), ease));
        animZ.KeyFrames.Add(new EasingDoubleKeyFrame(4, KeyTime.FromPercent(1.0), ease));

        animX.Completed += (_, _) =>
        {
            if (version != transferVersion) return;
            ClearWorkpieceAnimations();
            workpieceInTransit = false;
            EnsureSamplePlateAttached(false);
            markers.Children.Clear();
            if (passed is bool verdict) AddPlateToBin(verdict);
        };

        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetXProperty, animX);
        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetYProperty, animY);
        workpieceTransform.BeginAnimation(TranslateTransform3D.OffsetZProperty, animZ);
    }

    private void AddPlateToBin(bool passed)
    {
        var stack = passed ? okBinStack : ngBinStack;
        if (stack.Children.Count >= MaxVisibleBinStack) return;
        double cx = passed ? OkBinX : NgBinX;
        double cy = passed ? OkBinY : NgBinY;
        double z = 73 + stack.Children.Count * 6;
        var color = passed ? Color.FromRgb(167, 243, 208) : Color.FromRgb(253, 186, 116);
        stack.Children.Add(CreateBoxModel(cx - 68, cy - 48, z, 136, 96, 5, color));
    }

    private void ClearSortingBins()
    {
        okBinStack.Children.Clear();
        ngBinStack.Children.Clear();
    }

    private void UpdateMotion(Pose pose)
    {
        foreach (var (group, transform) in transforms)
        {
            transform.OffsetX = group is "XMotion" or "ZMotion" ? pose.X - 100 : 0;
            transform.OffsetY = group == "YMotion" ? pose.Y - 75 : 0;
            transform.OffsetZ = group == "ZMotion" ? 25 - pose.Z : 0;
        }
        if (!workpieceInTransit)
        {
            workpieceTransform.OffsetX = 0;
            workpieceTransform.OffsetY = pose.Y - 75;
            workpieceTransform.OffsetZ = 0;
        }
    }

    private void ShowInspection(GrayFrame frame, Inspection inspection)
    {
        ShowOverlay2D(frame, inspection);
        if (frame.ExpectedHoles is null) return;
        foreach (var defect in inspection.Defects)
        {
            var point = Vision.ToWorkpiece(frame, defect.Pixel);
            // Marker sits in workpieceGroup local coordinates, so it moves with the table AND glides into the NG bin.
            var dot = new MeshGeometry3D
            {
                Positions = new Point3DCollection(new[] { new Point3D(-5, -5, 79), new(5, -5, 79), new(5, 5, 79), new(-5, 5, 79) }),
                TriangleIndices = new Int32Collection([0, 1, 2, 0, 2, 3])
            };
            dot.Freeze();
            var material = new DiffuseMaterial(Brushes.OrangeRed);
            material.Freeze();
            markers.Children.Add(new GeometryModel3D(dot, material)
            {
                BackMaterial = material,
                Transform = new TranslateTransform3D(point.X, point.Y, 0)
            });
            if (markers.Children.Count > 100) markers.Children.RemoveAt(0);
        }
    }

    private void ShowOverlay2D(GrayFrame frame, Inspection inspection)
    {
        Overlay.Children.Clear();
        foreach (var hole in inspection.Holes)
        {
            double diameter = 2 * Math.Sqrt(hole.Area / Math.PI);
            var outline = new Ellipse { Width = diameter * 420 / frame.Width, Height = diameter * 320 / frame.Height, Stroke = Brushes.LimeGreen, StrokeThickness = 2 };
            Canvas.SetLeft(outline, hole.X * 420 / frame.Width - outline.Width / 2);
            Canvas.SetTop(outline, hole.Y * 320 / frame.Height - outline.Height / 2);
            Overlay.Children.Add(outline);
        }
        var label = new TextBlock
        {
            Text = inspection.Passed ? "OK" : "NG",
            FontSize = 25,
            FontWeight = FontWeights.Bold,
            Background = Brushes.Black,
            Foreground = inspection.Passed ? Brushes.LimeGreen : Brushes.OrangeRed
        };
        Canvas.SetLeft(label, 10); Canvas.SetTop(label, 10); Overlay.Children.Add(label);
        foreach (var defect in inspection.Defects)
        {
            var mark = new TextBlock
            {
                Text = "×",
                FontSize = 25,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.OrangeRed,
                ToolTip = defect.Kind
            };
            Canvas.SetLeft(mark, defect.Pixel.X * 420 / frame.Width - 9);
            Canvas.SetTop(mark, defect.Pixel.Y * 320 / frame.Height - 17);
            Overlay.Children.Add(mark);
        }
    }

    private void UpdateCamera()
    {
        double a = azimuth * Math.PI / 180, e = elevation * Math.PI / 180;
        var target = new Point3D(0, 20, 190);
        var offset = new Vector3D(distance * Math.Cos(e) * Math.Cos(a), distance * Math.Cos(e) * Math.Sin(a), distance * Math.Sin(e));
        camera.Position = target + offset;
        camera.LookDirection = -offset;
        camera.UpDirection = new(0, 0, 1);
        camera.FieldOfView = 43; camera.NearPlaneDistance = 1; camera.FarPlaneDistance = 10000;
    }

    private void StartOrbit(object sender, MouseButtonEventArgs e) { lastPointer = e.GetPosition(Scene); Scene.CaptureMouse(); }
    private void EndOrbit(object sender, MouseButtonEventArgs e) { lastPointer = null; Scene.ReleaseMouseCapture(); }
    private void Orbit(object sender, MouseEventArgs e)
    {
        if (lastPointer is not Point previous || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(Scene); azimuth -= (point.X - previous.X) * 0.4;
        elevation = Math.Clamp(elevation + (point.Y - previous.Y) * 0.4, -80, 80);
        lastPointer = point; UpdateCamera();
    }
    private void Zoom(object sender, MouseWheelEventArgs e) { distance = Math.Clamp(distance * Math.Pow(0.9, e.Delta / 120.0), 300, 3500); UpdateCamera(); }
    private void ResetView(object sender, RoutedEventArgs e) { azimuth = -112; elevation = 28; distance = 1220; UpdateCamera(); }
    private record CadPart(string group, double[][] vertices, int[][] triangles);
}
