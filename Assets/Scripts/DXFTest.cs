using UnityEngine;
using System.IO;
using netDxf;
using netDxf.Entities;

public class DXFTest : MonoBehaviour
{
    private string fileName = "test_floorplan.dxf";
    private string filePath;

    // I recently remembered that you can actually make headers, I'll try implement them for neatness but no promises.
    [Header("3D Generation Settings")]
    public float wallHeight = 3.0f;
    public float wallThickness = 0.2f;
    public Material wallMaterial;

    void Start()
    {
        filePath = Path.Combine(Application.streamingAssetsPath, fileName);

        //If the file doesn't exist, create a simple sample DXF automatically
        if (!File.Exists(filePath))
        {
            CreateSampleDXFFile();
        }

        //Read the DXF and render it into 3D space using the method further down
        LoadAndRenderDXF();
    }

    // This method is just for testing. Realistically actual target .dxf files won't be this simple, but its a start.
    void CreateSampleDXFFile()
    {
        Debug.Log($"Creating a clean sample DXF at: {filePath}");
        DxfDocument doc = new DxfDocument();

        // Create a specific layer for walls (Doing this so I can HOPEFULLY organise it later)
        netDxf.Tables.Layer wallLayer = new netDxf.Tables.Layer("Walls");
        doc.Layers.Add(wallLayer);

        // Define a 10x10 meter square room using 4 lines - Obviously very simple, but just a proof of concept.
        Line leftWall   = new Line(new netDxf.Vector2(0, 0),   new netDxf.Vector2(0, 10))  { Layer = wallLayer };
        Line topWall    = new Line(new netDxf.Vector2(0, 10),  new netDxf.Vector2(10, 10)) { Layer = wallLayer };
        Line rightWall  = new Line(new netDxf.Vector2(10, 10), new netDxf.Vector2(10, 0))  { Layer = wallLayer };
        Line bottomWall = new Line(new netDxf.Vector2(10, 0),  new netDxf.Vector2(2, 0))   { Layer = wallLayer };  // Leaves a 2-meter gap for a door!

        // Add lines to the document to actually have them load.
        doc.Entities.Add(leftWall);
        doc.Entities.Add(topWall);
        doc.Entities.Add(rightWall);
        doc.Entities.Add(bottomWall);

        // Save it to StreamingAssets folder - May need to re-evaluate this for final version.
        doc.Save(filePath);
    }

    void LoadAndRenderDXF()
    {
        Debug.Log($"Loading DXF from: {filePath}");
        DxfDocument dxf = DxfDocument.Load(filePath);
        
        if (dxf == null)
        {
            Debug.LogError("Failed to load DXF file.");
            return;
        }

        // Loop through all line entities in the file
        foreach (Line line in dxf.Entities.Lines)
        {
            // Only parse lines on "Walls" layer - hopefully gonna be useful later.
            if (line.Layer.Name.Equals("Walls", System.StringComparison.OrdinalIgnoreCase))
            {
                // Map DXF (X, Y) to Unity's horizontal floor plane (X, Z)
                UnityEngine.Vector3 startPoint = new UnityEngine.Vector3((float)line.StartPoint.X, 0, (float)line.StartPoint.Y);
                UnityEngine.Vector3 endPoint = new UnityEngine.Vector3((float)line.EndPoint.X, 0, (float)line.EndPoint.Y);

                GenerateWall3D(startPoint, endPoint);
            }
        }
    }

    void GenerateWall3D(UnityEngine.Vector3 start, UnityEngine.Vector3 end)
    {
        // Calculate length and layout of wall
        float length = UnityEngine.Vector3.Distance(start, end);
        UnityEngine.Vector3 midPoint = (start + end) / 2f;
        midPoint.y = wallHeight / 2f; // this offset is needed so it rests on the floor.

        // Create the basic cube object
        GameObject wallSegment = GameObject.CreatePrimitive(PrimitiveType.Cube);
        wallSegment.transform.position = midPoint;

        // Apply scale of X = thickness, Y = height, Z = line length
        wallSegment.transform.localScale = new UnityEngine.Vector3(wallThickness, wallHeight, length);

        // Rotate the cube to align with vector direction.
        UnityEngine.Vector3 direction = end - start;
        float angle = Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
        wallSegment.transform.rotation = Quaternion.Euler(0, angle, 0);

        // Apply optional material (might or might not use this later down the line, may as well have it)
        if (wallMaterial != null)
        {
            wallSegment.GetComponent<Renderer>().material = wallMaterial;
        }
    }
}
