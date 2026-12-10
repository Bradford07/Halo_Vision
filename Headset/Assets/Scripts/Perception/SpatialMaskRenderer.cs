using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

// Projects the mask from the color camera onto surfaces measured by the headset.
public class SpatialMaskRenderer : MonoBehaviour
{
    private const int Columns = 33;
    private const int Rows = 19;
    private const float RefreshInterval = 0.125f;
    private const float FrameTimeout = 0.6f;
    private const float MaxDistance = 6f;
    private const float MaxTriangleEdge = 0.45f;
    private const float MinGroundNormalY = 0.57f;

    [SerializeField] private Shader overlayShader;
    [SerializeField] private Color tint = new Color(0.24f, 0.9f, 0.92f, 0.7f);

    private readonly Vector3[] vertices = new Vector3[Columns * Rows];
    private readonly Vector2[] uvs = new Vector2[Columns * Rows];
    private readonly bool[] hasHit = new bool[Columns * Rows];
    private readonly List<int> triangles = new List<int>((Columns - 1) * (Rows - 1) * 6);
    private SpatialSurfaceMap surfaceMap;
    private Mesh mesh;
    private MeshRenderer overlay;
    private Material material;
    private RenderTexture displayedMask;
    private float nextRefresh;
    private float frameExpiresAt;

    public bool UseSpatialMask
    {
        get
        {
#if UNITY_WSA && !UNITY_EDITOR
            return isActiveAndEnabled && overlayShader != null && overlayShader.isSupported;
#else
            return false;
#endif
        }
    }

    private void LateUpdate()
    {
        if (surfaceMap != null)
            surfaceMap.Update(Camera.main);

        if (overlay != null && Time.unscaledTime >= frameExpiresAt)
            Hide();
    }

    public void Present(Texture mask, SensorCapture.FrameGeometry geometry)
    {
        if (!UseSpatialMask || Time.unscaledTime < nextRefresh)
            return;

        nextRefresh = Time.unscaledTime + RefreshInterval;
        surfaceMap ??= new SpatialSurfaceMap();

        Vector3 origin = geometry.CameraToWorld.MultiplyPoint3x4(Vector3.zero);
        PhysicsScene physics = surfaceMap.Physics;
        for (int row = 0; row < Rows; row++)
        {
            for (int column = 0; column < Columns; column++)
            {
                int i = row * Columns + column;
                Vector2 uv = new Vector2(column / (Columns - 1f), row / (Rows - 1f));
                uvs[i] = uv;
                hasHit[i] = physics.Raycast(origin, geometry.GetWorldRay(uv).direction,
                    out RaycastHit hit, MaxDistance, Physics.AllLayers, QueryTriggerInteraction.Ignore)
                    && hit.distance >= 0.6f && hit.normal.y >= MinGroundNormalY;
                vertices[i] = hasHit[i] ? hit.point + hit.normal * 0.008f : origin;
            }
        }

        triangles.Clear();
        for (int row = 0; row < Rows - 1; row++)
        {
            for (int column = 0; column < Columns - 1; column++)
            {
                int i = row * Columns + column;
                AddTriangle(i, i + Columns, i + 1);
                AddTriangle(i + 1, i + Columns, i + Columns + 1);
            }
        }

        if (triangles.Count == 0)
        {
            Hide();
            return;
        }

        EnsureOverlay();
        if (displayedMask == null || displayedMask.width != mask.width || displayedMask.height != mask.height)
        {
            ReleaseMask();
            displayedMask = new RenderTexture(mask.width, mask.height, 0, RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.Linear) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            displayedMask.Create();
        }

        // The model reuses its output texture. Keep the displayed texture and the
        // projected mesh from the same frame, even when projection runs less often.
        Graphics.Blit(mask, displayedMask);
        material.mainTexture = displayedMask;
        material.color = tint;
        mesh.Clear();
        mesh.vertices = vertices;
        mesh.uv = uvs;
        mesh.SetTriangles(triangles, 0);
        overlay.enabled = true;
        frameExpiresAt = Time.unscaledTime + FrameTimeout;
    }

    private void AddTriangle(int a, int b, int c)
    {
        // Skip triangles across missing depth and steep jumps between surfaces.
        const float maxEdgeSquared = MaxTriangleEdge * MaxTriangleEdge;
        if (!hasHit[a] || !hasHit[b] || !hasHit[c] ||
            (vertices[a] - vertices[b]).sqrMagnitude > maxEdgeSquared ||
            (vertices[b] - vertices[c]).sqrMagnitude > maxEdgeSquared ||
            (vertices[c] - vertices[a]).sqrMagnitude > maxEdgeSquared)
            return;

        triangles.Add(a);
        triangles.Add(b);
        triangles.Add(c);
    }

    private void EnsureOverlay()
    {
        if (overlay != null)
            return;

        // Vertices are already in Unity world coordinates. Keep the mesh separate
        // from the head-following controls and the PathSegmenter transform.
        var overlayObject = new GameObject("World path mask");
        var filter = overlayObject.AddComponent<MeshFilter>();
        mesh = new Mesh { name = "Projected path mask" };
        mesh.MarkDynamic();
        filter.sharedMesh = mesh;
        overlay = overlayObject.AddComponent<MeshRenderer>();
        overlay.shadowCastingMode = ShadowCastingMode.Off;
        overlay.receiveShadows = false;
        material = new Material(overlayShader);
        overlay.sharedMaterial = material;
    }

    public void Hide()
    {
        if (overlay != null)
            overlay.enabled = false;
    }

    private void OnDisable()
    {
        Hide();
        surfaceMap?.Dispose();
        surfaceMap = null;
        nextRefresh = 0;
    }

    private void OnApplicationPause(bool paused)
    {
        if (paused)
            Hide();
    }

    private void ReleaseMask()
    {
        if (displayedMask == null)
            return;

        displayedMask.Release();
        Destroy(displayedMask);
        displayedMask = null;
    }

    private void OnDestroy()
    {
        ReleaseMask();
        if (overlay != null)
            Destroy(overlay.gameObject);
        Destroy(mesh);
        Destroy(material);
    }
}
