using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using netDxf.Entities;
using netDxf.Units;
using UnityEngine;
using DxfDocument = netDxf.DxfDocument;
using DxfVector2 = netDxf.Vector2;
using DxfVector3 = netDxf.Vector3;

// DISCLOSURE: The contents of this file are currently ai assisted in order to help me understand the math as I'm no mathematician.
// I will spend a good bit of time analysing and comprehending the functionality of this file, cutting away parts that are excessive,
// and writing one that has as little ai intervention as possible.

/// <summary>
/// Loads a DXF floor plan and builds a simple 3D representation from wall-
/// centreline geometry.  It deliberately favours robust "best effort" parsing
/// over exact CAD fidelity: unsupported entities are skipped, block inserts are
/// exploded, and curved geometry is approximated with short straight segments.
/// </summary>
[DisallowMultipleComponent]
public class NextDXFTest : MonoBehaviour
{
    private const double ArcSegmentAngle = Math.PI / 32.0; // 5.625 degrees
    private const int MaxInsertDepth = 8;

    [Header("DXF Source")]
    [SerializeField] private string fileName = "TestBungalow.dxf";
    [SerializeField] private bool loadOnStart = true;

    [Header("3D Generation")]
    [SerializeField, Min(0.01f)] private float wallHeight = 3.0f;
    [SerializeField, Min(0.001f)] private float wallThickness = 0.2f;
    [SerializeField] private bool closeWallCorners = true;
    [SerializeField] private bool createFloor = true;
    [SerializeField, Min(0.001f)] private float floorThickness = 0.1f;
    [SerializeField, Min(0f)] private float floorMargin = 0.15f;
    [SerializeField] private bool addColliders = false;

    [Header("Scale")]
    [SerializeField] private bool fitToTargetSize = false;
    [SerializeField, Min(0.01f)] private float targetWidth = 20.0f;
    [SerializeField, Min(0.01f)] private float targetDepth = 20.0f;
    [SerializeField] private bool preserveAspectRatio = true;
    [SerializeField] private bool useDrawingUnits = true;
    [SerializeField, Tooltip("Metres per DXF unit. Leave at 0 to use the file's INSUNITS header.")]
    private float unitScaleOverride = 0.0f;
    [SerializeField, Tooltip("Flip the drawing's Y axis when mapping it to Unity's Z axis.")]
    private bool flipDrawingY = false;

    [Header("Layer Filtering")]
    [SerializeField, Tooltip("Case-insensitive regular expression matched against layer names.")]
    private string wallLayerPattern = @"wall|partition|shell";
    [SerializeField, Tooltip("Layers matching this are ignored even if they also match the wall pattern.")]
    private string ignoreLayerPattern = @"dim|text|annot|furn|title|defpoint|viewport|northpoint|north[-_ ]?arrow|grid|axis|section|detail|hatch";
    [SerializeField, Tooltip("If no wall layers are found, use every visible non-annotation layer.")]
    private bool useAllLayersWhenNoWallsFound = true;

    [Header("Materials")]
    public Material wallMaterial;
    public Material floorMaterial;

    private Transform generatedRoot;

    private struct Segment2D
    {
        public DxfVector2 A;
        public DxfVector2 B;

        public Segment2D(DxfVector2 a, DxfVector2 b)
        {
            A = a;
            B = b;
        }
    }

    private struct Bounds2D
    {
        public double MinX;
        public double MinY;
        public double MaxX;
        public double MaxY;

        public double Width { get { return MaxX - MinX; } }
        public double Depth { get { return MaxY - MinY; } }
        public DxfVector2 Center { get { return new DxfVector2((MinX + MaxX) * 0.5, (MinY + MaxY) * 0.5); } }
    }

    private void Start()
    {
        if (loadOnStart)
        {
            BuildFromFile();
        }
    }

    [ContextMenu("Rebuild From DXF")]
    public void BuildFromFile()
    {
        ClearGeneratedGeometry();

        string path = ResolveDxfPath();
        if (!File.Exists(path))
        {
            Debug.LogError($"[NextDXFTest] DXF file not found. Looked for '{fileName}' in StreamingAssets and Assets.");
            return;
        }

        DxfDocument document;
        try
        {
            using (FileStream stream = File.OpenRead(path))
            {
                document = DxfDocument.Load(stream);
            }
        }
        catch (Exception exception)
        {
            Debug.LogError($"[NextDXFTest] Failed to read '{path}': {exception.Message}");
            return;
        }

        if (document == null)
        {
            Debug.LogError($"[NextDXFTest] netDxf returned an empty document for '{path}'.");
            return;
        }

        try
        {
            BuildFromDocument(document, path);
        }
        catch (Exception exception)
        {
            Debug.LogError($"[NextDXFTest] Failed to build geometry from '{path}': {exception}");
        }
    }

    private void BuildFromDocument(DxfDocument document, string path)
    {
        Regex wallRegex = CreateRegex(wallLayerPattern);
        Regex ignoreRegex = CreateRegex(ignoreLayerPattern);

        List<Segment2D> segments = new List<Segment2D>();
        foreach (EntityObject entity in document.Entities.All)
        {
            CollectEntity(entity, segments, false, wallRegex, ignoreRegex, 0);
        }

        bool usedFallbackLayers = false;
        if (segments.Count == 0 && useAllLayersWhenNoWallsFound)
        {
            usedFallbackLayers = true;
            foreach (EntityObject entity in document.Entities.All)
            {
                CollectEntity(entity, segments, false, null, ignoreRegex, 0);
            }
        }

        if (segments.Count == 0)
        {
            Debug.LogError("[NextDXFTest] No usable line, polyline, arc, circle, spline or block geometry was found.");
            return;
        }

        Bounds2D bounds;
        if (!TryGetBounds(segments, out bounds))
        {
            Debug.LogError("[NextDXFTest] Could not calculate drawing bounds.");
            return;
        }

        double unitScale = ResolveUnitScale(document, bounds);
        double scaleX;
        double scaleZ;

        if (fitToTargetSize)
        {
            double width = Math.Max(bounds.Width, 1e-9);
            double depth = Math.Max(bounds.Depth, 1e-9);

            if (preserveAspectRatio)
            {
                double uniform = Math.Min(targetWidth / width, targetDepth / depth);
                scaleX = uniform;
                scaleZ = uniform;
            }
            else
            {
                scaleX = targetWidth / width;
                scaleZ = targetDepth / depth;
            }
        }
        else
        {
            scaleX = unitScale;
            scaleZ = unitScale;
        }

        if (!IsFinite(scaleX) || !IsFinite(scaleZ) || scaleX <= 0.0 || scaleZ <= 0.0)
        {
            Debug.LogError($"[NextDXFTest] Invalid render scale ({scaleX}, {scaleZ}).");
            return;
        }

        GameObject rootObject = new GameObject($"DXF: {Path.GetFileName(path)}");
        rootObject.transform.SetParent(transform, false);
        generatedRoot = rootObject.transform;

        DxfVector2 center = bounds.Center;

        if (createFloor)
        {
            CreateFloor(rootObject.transform, bounds, scaleX, scaleZ);
        }

        int wallCount = 0;
        float wallLength = Mathf.Max(0.001f, wallThickness);
        float halfThickness = wallLength * 0.5f;

        for (int i = 0; i < segments.Count; i++)
        {
            Segment2D segment = segments[i];
            Vector3 start = ToLocal(segment.A, center, scaleX, scaleZ);
            Vector3 end = ToLocal(segment.B, center, scaleX, scaleZ);
            Vector3 direction = end - start;
            float length = direction.magnitude;

            if (length < 0.001f)
            {
                continue;
            }

            Vector3 position = (start + end) * 0.5f;
            position.y = wallHeight * 0.5f;

            GameObject wall = CreatePrimitiveObject(
                $"Wall {wallCount++}",
                PrimitiveType.Cube,
                rootObject.transform,
                position,
                Quaternion.LookRotation(direction / length, Vector3.up),
                new Vector3(wallLength, wallHeight, length + (closeWallCorners ? halfThickness : 0.0f)),
                wallMaterial);

            if (!addColliders)
            {
                RemoveCollider(wall);
            }
        }

        string unitName = document.DrawingVariables != null
            ? document.DrawingVariables.InsUnits.ToString()
            : "Unknown";

        Debug.Log(
            $"[NextDXFTest] Loaded '{Path.GetFileName(path)}'. " +
            $"Entities: {CountEntities(document)}, wall segments: {wallCount}, " +
            $"source size: {bounds.Width:G6} x {bounds.Depth:G6} ({unitName}), " +
            $"unit scale: {unitScale:G6}, render scale: X={scaleX:G6} Z={scaleZ:G6}." +
            (usedFallbackLayers ? " No wall layers matched; rendered all non-annotation layers." : string.Empty));
    }

    private void CreateFloor(Transform parent, Bounds2D bounds, double scaleX, double scaleZ)
    {
        float width = (float)(bounds.Width * scaleX) + wallThickness + floorMargin * 2.0f;
        float depth = (float)(bounds.Depth * scaleZ) + wallThickness + floorMargin * 2.0f;

        GameObject floor = CreatePrimitiveObject(
            "Floor",
            PrimitiveType.Cube,
            parent,
            new Vector3(0.0f, -floorThickness * 0.5f, 0.0f),
            Quaternion.identity,
            new Vector3(Mathf.Max(width, 0.01f), floorThickness, Mathf.Max(depth, 0.01f)),
            floorMaterial);

        if (!addColliders)
        {
            RemoveCollider(floor);
        }
    }

    private void CollectEntity(
        EntityObject entity,
        List<Segment2D> segments,
        bool parentLayerMatched,
        Regex wallRegex,
        Regex ignoreRegex,
        int depth)
    {
        if (entity == null || !entity.IsVisible)
        {
            return;
        }

        if (entity.Layer != null && (!entity.Layer.IsVisible || entity.Layer.IsFrozen))
        {
            return;
        }

        string layerName = entity.Layer != null ? entity.Layer.Name : string.Empty;
        if (ignoreRegex != null && ignoreRegex.IsMatch(layerName))
        {
            return;
        }

        bool layerMatched = parentLayerMatched || wallRegex == null || wallRegex.IsMatch(layerName);

        if (entity is Insert insert)
        {
            // Explode inserts even when the insert itself sits on an
            // anonymous layer such as "0": the geometry inside the block may
            // still be on a named wall layer.  Children inherit the match only
            // when the insert itself matched, otherwise their own layers are
            // tested normally.
            if (depth >= MaxInsertDepth || IsAnnotationBlock(insert))
            {
                return;
            }

            List<EntityObject> children;
            try
            {
                children = insert.Explode();
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[NextDXFTest] Could not explode block '{insert.Block?.Name}': {exception.Message}");
                return;
            }

            if (children == null)
            {
                return;
            }

            foreach (EntityObject child in children)
            {
                CollectEntity(child, segments, layerMatched, wallRegex, ignoreRegex, depth + 1);
            }

            return;
        }

        if (!layerMatched)
        {
            return;
        }

        try
        {
            ExtractGeometry(entity, segments);
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"[NextDXFTest] Skipped {entity.Type} on layer '{layerName}': {exception.Message}");
        }
    }

    private static bool IsAnnotationBlock(Insert insert)
    {
        string blockName = insert.Block != null ? insert.Block.Name : string.Empty;
        return Regex.IsMatch(
            blockName,
            @"title|north|arrow|dim|symbol|text|label",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static void ExtractGeometry(EntityObject entity, List<Segment2D> segments)
    {
        if (entity is Line line)
        {
            AddSegment(
                new DxfVector2(line.StartPoint.X, line.StartPoint.Y),
                new DxfVector2(line.EndPoint.X, line.EndPoint.Y),
                segments);
            return;
        }

        if (entity is Polyline2D polyline2D)
        {
            AddPolyline2D(polyline2D, segments);
            return;
        }

        if (entity is Polyline3D polyline3D)
        {
            AddPointStrip(polyline3D.Vertexes, polyline3D.IsClosed, segments);
            return;
        }

        if (entity is Arc arc)
        {
            AddArc(arc, segments);
            return;
        }

        if (entity is Circle circle)
        {
            AddArc(
                new DxfVector2(circle.Center.X, circle.Center.Y),
                circle.Radius,
                0.0,
                Math.PI * 2.0,
                segments);
            return;
        }

        if (entity is Ellipse ellipse)
        {
            List<DxfVector2> points = ellipse.PolygonalVertexes(64);
            AddPointStrip(points, ellipse.IsFullEllipse, segments);
            return;
        }

        if (entity is Spline spline)
        {
            List<DxfVector3> points = spline.PolygonalVertexes(64);
            AddPointStrip(points, spline.IsClosed || spline.IsClosedPeriodic, segments);
            return;
        }

        if (entity is Solid solid)
        {
            AddQuad(solid.FirstVertex, solid.SecondVertex, solid.ThirdVertex, solid.FourthVertex, segments);
            return;
        }

        if (entity is Trace trace)
        {
            AddQuad(trace.FirstVertex, trace.SecondVertex, trace.ThirdVertex, trace.FourthVertex, segments);
            return;
        }

        if (entity is Face3D face)
        {
            AddQuad(face.FirstVertex, face.SecondVertex, face.ThirdVertex, face.FourthVertex, segments);
            return;
        }

        if (entity is Hatch hatch)
        {
            foreach (HatchBoundaryPath path in hatch.BoundaryPaths)
            {
                if (path.Entities == null)
                {
                    continue;
                }

                foreach (EntityObject boundaryEntity in path.Entities)
                {
                    ExtractGeometry(boundaryEntity, segments);
                }
            }
        }
    }

    private static void AddPolyline2D(Polyline2D polyline, List<Segment2D> segments)
    {
        List<Polyline2DVertex> vertices = polyline.Vertexes;
        if (vertices == null || vertices.Count < 2)
        {
            return;
        }

        for (int i = 0; i < vertices.Count - 1; i++)
        {
            AddBulgeSegment(vertices[i], vertices[i + 1], segments);
        }

        if (polyline.IsClosed)
        {
            AddBulgeSegment(vertices[vertices.Count - 1], vertices[0], segments);
        }
    }

    private static void AddBulgeSegment(Polyline2DVertex startVertex, Polyline2DVertex endVertex, List<Segment2D> segments)
    {
        DxfVector2 start = startVertex.Position;
        DxfVector2 end = endVertex.Position;
        double bulge = startVertex.Bulge;

        if (Math.Abs(bulge) < 1e-12)
        {
            AddSegment(start, end, segments);
            return;
        }

        double deltaX = end.X - start.X;
        double deltaY = end.Y - start.Y;
        double chord = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
        if (chord < 1e-12)
        {
            return;
        }

        double sweep = 4.0 * Math.Atan(bulge);
        double halfSweep = sweep * 0.5;
        double radius = chord / (2.0 * Math.Abs(Math.Sin(halfSweep)));

        // The centre lies on the chord's perpendicular bisector.
        double offset = (chord * 0.5) / Math.Tan(halfSweep);
        double leftX = -deltaY / chord;
        double leftY = deltaX / chord;
        DxfVector2 midpoint = new DxfVector2((start.X + end.X) * 0.5, (start.Y + end.Y) * 0.5);
        DxfVector2 center = new DxfVector2(
            midpoint.X + leftX * offset,
            midpoint.Y + leftY * offset);

        double startAngle = Math.Atan2(start.Y - center.Y, start.X - center.X);
        AddArc(center, radius, startAngle, sweep, segments);
    }

    private static void AddArc(Arc arc, List<Segment2D> segments)
    {
        double start = arc.StartAngle * Math.PI / 180.0;
        double end = arc.EndAngle * Math.PI / 180.0;
        double sweep = end - start;

        while (sweep <= 0.0)
        {
            sweep += Math.PI * 2.0;
        }

        if (sweep > Math.PI * 2.0)
        {
            sweep = Math.PI * 2.0;
        }

        AddArc(
            new DxfVector2(arc.Center.X, arc.Center.Y),
            arc.Radius,
            start,
            sweep,
            segments);
    }

    private static void AddArc(
        DxfVector2 center,
        double radius,
        double startAngle,
        double sweepAngle,
        List<Segment2D> segments)
    {
        if (!IsFinite(center) || !IsFinite(radius) || radius <= 0.0 || Math.Abs(sweepAngle) < 1e-12)
        {
            return;
        }

        int steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(sweepAngle) / ArcSegmentAngle));
        DxfVector2 previous = PointOnCircle(center, radius, startAngle);

        for (int i = 1; i <= steps; i++)
        {
            double angle = startAngle + sweepAngle * i / steps;
            DxfVector2 current = PointOnCircle(center, radius, angle);
            AddSegment(previous, current, segments);
            previous = current;
        }
    }

    private static DxfVector2 PointOnCircle(DxfVector2 center, double radius, double angle)
    {
        return new DxfVector2(
            center.X + radius * Math.Cos(angle),
            center.Y + radius * Math.Sin(angle));
    }

    private static void AddPointStrip(IReadOnlyList<DxfVector2> points, bool close, List<Segment2D> segments)
    {
        if (points == null || points.Count < 2)
        {
            return;
        }

        for (int i = 0; i < points.Count - 1; i++)
        {
            AddSegment(points[i], points[i + 1], segments);
        }

        if (close)
        {
            AddSegment(points[points.Count - 1], points[0], segments);
        }
    }

    private static void AddPointStrip(IReadOnlyList<DxfVector3> points, bool close, List<Segment2D> segments)
    {
        if (points == null || points.Count < 2)
        {
            return;
        }

        DxfVector2 previous = new DxfVector2(points[0].X, points[0].Y);
        for (int i = 1; i < points.Count; i++)
        {
            DxfVector2 current = new DxfVector2(points[i].X, points[i].Y);
            AddSegment(previous, current, segments);
            previous = current;
        }

        if (close)
        {
            AddSegment(previous, new DxfVector2(points[0].X, points[0].Y), segments);
        }
    }

    private static void AddQuad(
        DxfVector2 first,
        DxfVector2 second,
        DxfVector2 third,
        DxfVector2 fourth,
        List<Segment2D> segments)
    {
        AddSegment(first, second, segments);
        AddSegment(second, third, segments);
        AddSegment(third, fourth, segments);
        AddSegment(fourth, first, segments);
    }

    private static void AddQuad(
        DxfVector3 first,
        DxfVector3 second,
        DxfVector3 third,
        DxfVector3 fourth,
        List<Segment2D> segments)
    {
        AddQuad(
            new DxfVector2(first.X, first.Y),
            new DxfVector2(second.X, second.Y),
            new DxfVector2(third.X, third.Y),
            new DxfVector2(fourth.X, fourth.Y),
            segments);
    }

    private static void AddSegment(DxfVector2 start, DxfVector2 end, List<Segment2D> segments)
    {
        if (!IsFinite(start) || !IsFinite(end))
        {
            return;
        }

        double deltaX = end.X - start.X;
        double deltaY = end.Y - start.Y;
        if (deltaX * deltaX + deltaY * deltaY < 1e-18)
        {
            return;
        }

        segments.Add(new Segment2D(start, end));
    }

    private static bool TryGetBounds(List<Segment2D> segments, out Bounds2D bounds)
    {
        bounds = new Bounds2D
        {
            MinX = double.PositiveInfinity,
            MinY = double.PositiveInfinity,
            MaxX = double.NegativeInfinity,
            MaxY = double.NegativeInfinity
        };

        foreach (Segment2D segment in segments)
        {
            Include(ref bounds, segment.A);
            Include(ref bounds, segment.B);
        }

        return IsFinite(bounds.MinX)
            && IsFinite(bounds.MinY)
            && IsFinite(bounds.MaxX)
            && IsFinite(bounds.MaxY)
            && bounds.MaxX >= bounds.MinX
            && bounds.MaxY >= bounds.MinY;
    }

    private static void Include(ref Bounds2D bounds, DxfVector2 point)
    {
        if (!IsFinite(point))
        {
            return;
        }

        if (point.X < bounds.MinX) bounds.MinX = point.X;
        if (point.Y < bounds.MinY) bounds.MinY = point.Y;
        if (point.X > bounds.MaxX) bounds.MaxX = point.X;
        if (point.Y > bounds.MaxY) bounds.MaxY = point.Y;
    }

    private double ResolveUnitScale(DxfDocument document, Bounds2D bounds)
    {
        if (unitScaleOverride > 0.0f)
        {
            return unitScaleOverride;
        }

        if (!useDrawingUnits)
        {
            return 1.0;
        }

        DrawingUnits units = document.DrawingVariables != null
            ? document.DrawingVariables.InsUnits
            : DrawingUnits.Unitless;

        switch (units)
        {
            case DrawingUnits.Inches: return 0.0254;
            case DrawingUnits.Feet: return 0.3048;
            case DrawingUnits.Miles: return 1609.344;
            case DrawingUnits.Millimeters: return 0.001;
            case DrawingUnits.Centimeters: return 0.01;
            case DrawingUnits.Meters: return 1.0;
            case DrawingUnits.Kilometers: return 1000.0;
            case DrawingUnits.Microinches: return 2.54e-8;
            case DrawingUnits.Mils: return 2.54e-5;
            case DrawingUnits.Yards: return 0.9144;
            case DrawingUnits.Angstroms: return 1e-10;
            case DrawingUnits.Nanometers: return 1e-9;
            case DrawingUnits.Microns: return 1e-6;
            case DrawingUnits.Decimeters: return 0.1;
            case DrawingUnits.Decameters: return 10.0;
            case DrawingUnits.Hectometers: return 100.0;
            case DrawingUnits.Gigameters: return 1e9;
            case DrawingUnits.AstronomicalUnits: return 1.495978707e11;
            case DrawingUnits.LightYears: return 9.4607304725808e15;
            case DrawingUnits.Parsecs: return 3.08567758149137e16;
            case DrawingUnits.USSurveyFeet: return 1200.0 / 3937.0;
            case DrawingUnits.USSurveyInches: return (1200.0 / 3937.0) / 12.0;
            case DrawingUnits.USSurveyYards: return (1200.0 / 3937.0) * 3.0;
            case DrawingUnits.USSurveyMiles: return (1200.0 / 3937.0) * 5280.0;
            case DrawingUnits.Unitless:
            default:
                // Unitless files are common.  A large coordinate range is
                // usually millimetres; a small one is usually metres.
                double maxSize = Math.Max(bounds.Width, bounds.Depth);
                if (maxSize > 2000.0) return 0.001;
                if (maxSize > 200.0) return 0.01;
                return 1.0;
        }
    }

    private Vector3 ToLocal(DxfVector2 point, DxfVector2 center, double scaleX, double scaleZ)
    {
        double x = (point.X - center.X) * scaleX;
        double z = (point.Y - center.Y) * scaleZ;
        if (flipDrawingY)
        {
            z = -z;
        }

        return new Vector3((float)x, 0.0f, (float)z);
    }

    private string ResolveDxfPath()
    {
        if (Path.IsPathRooted(fileName))
        {
            return fileName;
        }

        string streamingAssetsPath = Path.Combine(Application.streamingAssetsPath, fileName);
        if (File.Exists(streamingAssetsPath))
        {
            return streamingAssetsPath;
        }

#if UNITY_EDITOR
        // Allows the script to keep working if the file is still in Assets/
        // rather than StreamingAssets/ while experimenting in the editor.
        string assetsPath = Path.Combine(Application.dataPath, fileName);
        if (File.Exists(assetsPath))
        {
            return assetsPath;
        }
#endif

        return streamingAssetsPath;
    }

    private static Regex CreateRegex(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }

        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException exception)
        {
            Debug.LogWarning($"[NextDXFTest] Invalid layer pattern '{pattern}': {exception.Message}");
            return null;
        }
    }

    private static int CountEntities(DxfDocument document)
    {
        int count = 0;
        foreach (EntityObject unused in document.Entities.All)
        {
            count++;
        }

        return count;
    }

    private static GameObject CreatePrimitiveObject(
        string name,
        PrimitiveType primitiveType,
        Transform parent,
        Vector3 localPosition,
        Quaternion localRotation,
        Vector3 localScale,
        Material material)
    {
        GameObject gameObject = GameObject.CreatePrimitive(primitiveType);
        gameObject.name = name;
        gameObject.transform.SetParent(parent, false);
        gameObject.transform.localPosition = localPosition;
        gameObject.transform.localRotation = localRotation;
        gameObject.transform.localScale = localScale;

        if (material != null)
        {
            Renderer renderer = gameObject.GetComponent<Renderer>();
            if (renderer != null)
            {
                renderer.sharedMaterial = material;
            }
        }

        return gameObject;
    }

    private void RemoveCollider(GameObject gameObject)
    {
        Collider collider = gameObject.GetComponent<Collider>();
        if (collider == null)
        {
            return;
        }

        if (Application.isPlaying)
        {
            Destroy(collider);
        }
        else
        {
            DestroyImmediate(collider);
        }
    }

    private void ClearGeneratedGeometry()
    {
        if (generatedRoot == null)
        {
            return;
        }

        if (Application.isPlaying)
        {
            Destroy(generatedRoot.gameObject);
        }
        else
        {
            DestroyImmediate(generatedRoot.gameObject);
        }

        generatedRoot = null;
    }

    private static bool IsFinite(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static bool IsFinite(DxfVector2 value)
    {
        return IsFinite(value.X) && IsFinite(value.Y);
    }

    private void OnValidate()
    {
        wallHeight = Mathf.Max(0.01f, wallHeight);
        wallThickness = Mathf.Max(0.001f, wallThickness);
        floorThickness = Mathf.Max(0.001f, floorThickness);
        targetWidth = Mathf.Max(0.01f, targetWidth);
        targetDepth = Mathf.Max(0.01f, targetDepth);
        unitScaleOverride = Mathf.Max(0f, unitScaleOverride);
    }
}
