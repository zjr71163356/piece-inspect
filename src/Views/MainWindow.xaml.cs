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
    private GeometryModel3D? pcbSurfaceModel;
    private readonly List<GeometryModel3D> infeedPlates = [];
    private bool workpieceInTransit;
    private int transferVersion;
    private readonly PerspectiveCamera camera = new();
    private Point? lastPointer;
    private double azimuth = -112, elevation = 28, distance = 1220;

    public MainWindow(StationViewModel? station = null)
    {
        viewModel = station ?? new StationViewModel(null, null,
            Environment.GetEnvironmentVariable("MOTIONVISION_SQL_CONNECTION_STRING"),
            defaultPcbMode: true);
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
        viewModel.WorkpieceVisualChanged += UpdateWorkpieceAppearance;
        UpdateWorkpieceAppearance(viewModel.IsPcbMode, PcbDataset.Samples.FirstOrDefault());
        UpdateMotion(viewModel.Motion.Position);
        UpdateCamera();
    }

    private void BuildLoadingAndSortingStations(Model3DGroup root)
    {
        var pedestalColor = Color.FromRgb(48, 54, 64);

        // Left infeed buffer magazine (X = -215, Y = -20)
        root.Children.Add(CreateBoxModel(InfeedX - 70, InfeedY - 55, 0, 140, 110, 63, pedestalColor));
        root.Children.Add(CreateBoxModel(InfeedX - 80, InfeedY - 60, 63, 160, 120, 10, Color.FromRgb(76, 86, 102)));
        // Waiting plates stacked on infeed tray
        var plate1 = CreateBoxModel(InfeedX - 68, InfeedY - 48, 73, 136, 96, 5, Color.FromRgb(203, 213, 225));
        var plate2 = CreateBoxModel(InfeedX - 68, InfeedY - 48, 79, 136, 96, 5, Color.FromRgb(220, 228, 238));
        infeedPlates.Add(plate1);
        infeedPlates.Add(plate2);
        root.Children.Add(plate1);
        root.Children.Add(plate2);

        // Right front OK green sorting bin (X = +215, Y = -85, open on -X side)
        AddSortingBin(root, OkBinX, OkBinY, pedestalColor, Color.FromRgb(16, 185, 129), Color.FromRgb(5, 150, 105));

        // Right back NG orange-red reject bin (X = +215, Y = +55, open on -X side)
        AddSortingBin(root, NgBinX, NgBinY, pedestalColor, Color.FromRgb(234, 88, 12), Color.FromRgb(194, 65, 12));
    }

    private void UpdateWorkpieceAppearance(bool pcbMode, PcbSample? sample)
    {
        if (pcbSurfaceModel is not null)
        {
            workpieceGroup.Children.Remove(pcbSurfaceModel);
            pcbSurfaceModel = null;
        }

        if (samplePlateModel is not null)
        {
            var bodyBrush = new SolidColorBrush(pcbMode ? Color.FromRgb(18, 92, 46) : Color.FromRgb(226, 232, 240));
            bodyBrush.Freeze();
            var bodyMat = new DiffuseMaterial(bodyBrush);
            bodyMat.Freeze();
            samplePlateModel.Material = bodyMat;
            samplePlateModel.BackMaterial = bodyMat;
        }

        foreach (var plate in infeedPlates)
        {
            var brush = new SolidColorBrush(pcbMode ? Color.FromRgb(22, 112, 54) : Color.FromRgb(212, 222, 234));
            brush.Freeze();
            var mat = new DiffuseMaterial(brush);
            mat.Freeze();
            plate.Material = mat;
            plate.BackMaterial = mat;
        }

        if (pcbMode)
        {
            var texture = PcbDataset.LoadBoardPreviewTexture(sample);
            if (texture is not null)
            {
                var mesh = new MeshGeometry3D
                {
                    Positions =
                    [
                        new(-70, -50, 78.25),
                        new(70, -50, 78.25),
                        new(70, 50, 78.25),
                        new(-70, 50, 78.25)
                    ],
                    TextureCoordinates =
                    [
                        new(0, 1),
                        new(1, 1),
                        new(1, 0),
                        new(0, 0)
                    ],
                    TriangleIndices = [0, 1, 2, 0, 2, 3]
                };
                mesh.Freeze();
                var imgBrush = new ImageBrush(texture) { Stretch = Stretch.Fill };
                imgBrush.Freeze();
                var mat = new DiffuseMaterial(imgBrush);
                mat.Freeze();
                pcbSurfaceModel = new GeometryModel3D(mesh, mat) { BackMaterial = mat };
                if (samplePlateModel is not null && workpieceGroup.Children.Contains(samplePlateModel))
                    workpieceGroup.Children.Insert(1, pcbSurfaceModel);
            }
        }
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

        if (pcbSurfaceModel is not null)
        {
            bool hasSurface = workpieceGroup.Children.Contains(pcbSurfaceModel);
            if (visible && !hasSurface) workpieceGroup.Children.Insert(Math.Min(1, workpieceGroup.Children.Count), pcbSurfaceModel);
            else if (!visible && hasSurface) workpieceGroup.Children.Remove(pcbSurfaceModel);
        }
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
        var color = viewModel.IsPcbMode
            ? (passed ? Color.FromRgb(22, 128, 61) : Color.FromRgb(154, 52, 18))
            : (passed ? Color.FromRgb(167, 243, 208) : Color.FromRgb(253, 186, 116));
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
        if (frame.ExpectedHoles is null && frame.Engine == InspectionEngineKind.FourHoleOpenCv) return;
        foreach (var defect in inspection.Defects)
        {
            var point = Vision.ToWorkpiece(frame, defect.Pixel);
            if (Math.Abs(point.X) > 72 || Math.Abs(point.Y) > 52) continue;
            // Marker sits in workpieceGroup local coordinates, so it moves with the table AND glides into the NG bin.
            var dot = new MeshGeometry3D
            {
                Positions = new Point3DCollection(new[] { new Point3D(-4.5, -4.5, 79.4), new(4.5, -4.5, 79.4), new(4.5, 4.5, 79.4), new(-4.5, 4.5, 79.4) }),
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
        double sx = 420.0 / frame.Width;
        double sy = 320.0 / frame.Height;

        foreach (var hole in inspection.Holes)
        {
            double diameter = 2 * Math.Sqrt(hole.Area / Math.PI);
            var outline = new Ellipse { Width = diameter * sx, Height = diameter * sy, Stroke = Brushes.LimeGreen, StrokeThickness = 2 };
            Canvas.SetLeft(outline, hole.X * sx - outline.Width / 2);
            Canvas.SetTop(outline, hole.Y * sy - outline.Height / 2);
            Overlay.Children.Add(outline);
        }

        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 17, 19, 23)),
            BorderBrush = inspection.Passed ? Brushes.LimeGreen : Brushes.OrangeRed,
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 1, 7, 1),
            Child = new TextBlock
            {
                Text = inspection.Passed ? "OK" : $"NG · {inspection.Defects.Count}",
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                Foreground = inspection.Passed ? Brushes.LimeGreen : Brushes.OrangeRed
            }
        };
        Canvas.SetLeft(badge, 8);
        Canvas.SetTop(badge, 8);
        Overlay.Children.Add(badge);

        foreach (var defect in inspection.Defects)
        {
            if (defect.Box is BoundingBox box)
            {
                double left = Math.Clamp(box.X * sx, 0, 416);
                double top = Math.Clamp(box.Y * sy, 0, 316);
                double w = Math.Max(14, Math.Min(420 - left, box.Width * sx));
                double h = Math.Max(14, Math.Min(320 - top, box.Height * sy));

                var rect = new Rectangle
                {
                    Width = w,
                    Height = h,
                    Stroke = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x2E)),
                    StrokeThickness = 2,
                    Fill = new SolidColorBrush(Color.FromArgb(36, 0xFF, 0x4D, 0x2E)),
                    RadiusX = 2,
                    RadiusY = 2
                };
                Canvas.SetLeft(rect, left);
                Canvas.SetTop(rect, top);
                Overlay.Children.Add(rect);

                string tagText = defect.Confidence is double conf ? $"{defect.Kind} {conf:F2}" : defect.Kind;
                var tag = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(225, 0xDC, 0x26, 0x26)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1, 4, 1),
                    Child = new TextBlock
                    {
                        Text = tagText,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White
                    }
                };
                double tagLeft = Math.Clamp(left, 2, 330);
                double tagTop = top >= 20 ? top - 19 : Math.Min(298, top + h + 2);
                Canvas.SetLeft(tag, tagLeft);
                Canvas.SetTop(tag, tagTop);
                Overlay.Children.Add(tag);
            }
            else
            {
                var mark = new TextBlock
                {
                    Text = "×",
                    FontSize = 25,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.OrangeRed,
                    ToolTip = defect.Kind
                };
                Canvas.SetLeft(mark, defect.Pixel.X * sx - 9);
                Canvas.SetTop(mark, defect.Pixel.Y * sy - 17);
                Overlay.Children.Add(mark);
            }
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
