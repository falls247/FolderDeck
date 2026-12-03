using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using FolderDeck.Core.Listing;

namespace FolderDeck.Shell;

/// <summary>
/// The app's own marks of the cloud files states (<see cref="CloudSyncState"/>), for the items whose sync
/// app has no overlay to give (OneDrive's Files On-Demand: Windows draws these marks itself, the overlay
/// handlers answer "none"). Vector drawings in a 16-unit box, close to Explorer's in shape and colour but
/// not the same pictures. The colours do not follow the theme: like Explorer's they sit on the icon, and
/// each mark has a white fill or rim of its own. Made once per state and size, frozen (any thread).
/// </summary>
public static class CloudStateIcons
{
    private static readonly ConcurrentDictionary<(CloudSyncState State, int Size), ImageSource?> Corners = new();
    private static readonly ConcurrentDictionary<CloudSyncState, ImageSource?> Marks = new();

    private static readonly Brush Blue = Frozen(new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4)));
    private static readonly Brush Green = Frozen(new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x10)));
    private static readonly Brush Red = Frozen(new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)));
    private static readonly Brush Amber = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB9, 0x00)));
    private static readonly Brush Grey = Frozen(new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A)));
    private static readonly Brush Ink = Frozen(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)));

    /// <summary>
    /// The mark in the lower left corner of a transparent square of <paramref name="sizePx"/> (16, 32 or 48),
    /// as the shell's overlay pictures are; null for <see cref="CloudSyncState.None"/>.
    /// </summary>
    public static ImageSource? Corner(CloudSyncState state, int sizePx) =>
        state == CloudSyncState.None ? null : Corners.GetOrAdd((state, sizePx), key =>
        {
            if (Draw(key.State) is not { } mark)
            {
                return null;
            }

            double side = key.Size <= 16 ? 10 : key.Size * 0.5;
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, key.Size, key.Size))));
            var placed = new DrawingGroup { Transform = new MatrixTransform(side / 16, 0, 0, side / 16, 0, key.Size - side) };
            placed.Children.Add(mark);
            group.Children.Add(placed);
            return Frozen(new DrawingImage(group));
        });

    /// <summary>The mark alone, filling its box (the details view's 状態 column); null for none.</summary>
    public static ImageSource? Mark(CloudSyncState state) =>
        state == CloudSyncState.None ? null : Marks.GetOrAdd(state, s =>
        {
            if (Draw(s) is not { } mark)
            {
                return null;
            }

            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
            group.Children.Add(mark);
            return Frozen(new DrawingImage(group));
        });

    private static Drawing? Draw(CloudSyncState state)
    {
        var group = new DrawingGroup();
        switch (state)
        {
            case CloudSyncState.OnlineOnly:
                // a cloud: white inside, blue outline
                group.Children.Add(Shape("M4.5,13 H12 A3,3 0 0 0 12.3,7 A4.2,4.2 0 0 0 4.3,7.6 A2.75,2.75 0 0 0 4.5,13 Z", Brushes.White, Pen(Blue, 1.4)));
                break;
            case CloudSyncState.Available:
                // a green ring with a check, white inside
                group.Children.Add(new GeometryDrawing(Brushes.White, Pen(Green, 1.4), new EllipseGeometry(new Point(8, 8), 6.3, 6.3)));
                group.Children.Add(Shape("M5,8.2 L7.1,10.3 L11,6.2", null, Pen(Green, 1.6)));
                break;
            case CloudSyncState.AlwaysKept:
                // a green disc with a white check
                group.Children.Add(new GeometryDrawing(Green, Pen(Brushes.White, 1), new EllipseGeometry(new Point(8, 8), 7, 7)));
                group.Children.Add(Shape("M5,8.2 L7.1,10.3 L11,6.2", null, Pen(Brushes.White, 1.7)));
                break;
            case CloudSyncState.Syncing:
                // a blue disc with two white arrows going round (gaps wide enough to read as arrows at 10 px)
                group.Children.Add(new GeometryDrawing(Blue, Pen(Brushes.White, 1), new EllipseGeometry(new Point(8, 8), 7, 7)));
                group.Children.Add(Shape("M11.8,8 A3.8,3.8 0 0 0 5.31,5.31 M4.2,8 A3.8,3.8 0 0 0 10.69,10.69", null, Pen(Brushes.White, 1.4)));
                group.Children.Add(Shape("M3.97,6.66 L6.51,6.51 L4.11,4.11 Z M12.03,9.34 L9.49,9.49 L11.89,11.89 Z", Brushes.White, null));
                break;
            case CloudSyncState.Error:
                // a red disc with a white cross
                group.Children.Add(new GeometryDrawing(Red, Pen(Brushes.White, 1), new EllipseGeometry(new Point(8, 8), 7, 7)));
                group.Children.Add(Shape("M5.6,5.6 L10.4,10.4 M10.4,5.6 L5.6,10.4", null, Pen(Brushes.White, 1.7)));
                break;
            case CloudSyncState.Warning:
                // an amber triangle with a dark "!"
                group.Children.Add(Shape("M8,1.5 L15,14 H1 Z", Amber, Pen(Brushes.White, 1)));
                group.Children.Add(Shape("M8,5.6 V9.6", null, Pen(Ink, 1.6)));
                group.Children.Add(new GeometryDrawing(Ink, null, new EllipseGeometry(new Point(8, 11.8), 0.95, 0.95)));
                break;
            case CloudSyncState.Excluded:
                // a grey ring with a bar, white inside (Explorer's "excluded from the sync")
                group.Children.Add(new GeometryDrawing(Brushes.White, Pen(Grey, 1.4), new EllipseGeometry(new Point(8, 8), 6.3, 6.3)));
                group.Children.Add(Shape("M5,8 H11", null, Pen(Grey, 1.6)));
                break;
            default:
                return null;
        }

        return group;
    }

    private static GeometryDrawing Shape(string data, Brush? fill, Pen? pen) => new(fill, pen, Geometry.Parse(data));

    private static Pen Pen(Brush brush, double thickness) => new(brush, thickness)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round,
    };

    private static T Frozen<T>(T freezable)
        where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
