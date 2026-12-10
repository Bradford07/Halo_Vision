using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.XR;
using Object = UnityEngine.Object;

// Keeps the headset's surface colliders outside the scene used by the UI and
// interaction system. They are only queried by the path mask renderer.
internal sealed class SpatialSurfaceMap : IDisposable
{
    private const string MeshSubsystemId = "OpenXR Mesh Extension";
    private const float UpdateInterval = 0.5f;
    private const int MaxRequestsInFlight = 2;
    private static readonly Vector3 Extents = new Vector3(6f, 4f, 6f);

    private sealed class Surface
    {
        public MeshCollider Collider;
        public Mesh Mesh;
        public bool NeedsUpdate = true;
        public bool RequestPending;
    }

    private readonly Scene scene = SceneManager.CreateScene("Halo Vision Spatial Surfaces",
        new CreateSceneParameters(LocalPhysicsMode.Physics3D));
    private readonly List<XRMeshSubsystem> subsystems = new List<XRMeshSubsystem>();
    private readonly List<MeshInfo> meshInfos = new List<MeshInfo>();
    private readonly Dictionary<MeshId, Surface> surfaces = new Dictionary<MeshId, Surface>();
    private XRMeshSubsystem subsystem;
    private bool startedHere;
    private int pendingRequests;
    private float nextUpdate;
    private bool disposed;

    public PhysicsScene Physics => scene.GetPhysicsScene();

    public void Update(Camera camera)
    {
        if (camera == null || Time.unscaledTime < nextUpdate)
            return;

        nextUpdate = Time.unscaledTime + UpdateInterval;
        if (subsystem == null)
        {
            SubsystemManager.GetSubsystems(subsystems);
            subsystem = subsystems.Find(candidate => candidate.SubsystemDescriptor.id == MeshSubsystemId);
            if (subsystem == null)
                return;
        }

        if (!subsystem.running)
        {
            subsystem.Start();
            startedHere = true;
            if (!subsystem.running)
                return;
        }

        // The scene's tracked camera is rooted at the OpenXR tracking origin.
        subsystem.SetBoundingVolume(camera.transform.position, Extents);
        if (subsystem.TryGetMeshInfos(meshInfos))
        {
            foreach (MeshInfo info in meshInfos)
            {
                if (info.ChangeState == MeshChangeState.Removed)
                {
                    if (surfaces.TryGetValue(info.MeshId, out Surface removed))
                        RemoveSurface(info.MeshId, removed);
                    continue;
                }

                if (!surfaces.TryGetValue(info.MeshId, out Surface surface))
                {
                    surface = new Surface();
                    surfaces.Add(info.MeshId, surface);
                }
                else if (info.ChangeState != MeshChangeState.Unchanged)
                {
                    surface.NeedsUpdate = true;
                }
            }
        }

        foreach (var pair in surfaces)
        {
            if (pendingRequests >= MaxRequestsInFlight)
                break;

            if (pair.Value.NeedsUpdate && !pair.Value.RequestPending)
                RequestSurface(pair.Key, pair.Value);
        }
    }

    private void RequestSurface(MeshId id, Surface surface)
    {
        surface.NeedsUpdate = false;
        surface.RequestPending = true;
        pendingRequests++;
        var mesh = new Mesh { name = "OpenXR surface" };

        // With the default mesh generation options Unity applies the tracking
        // transform to the vertices, so collider objects stay at the origin.
        subsystem.GenerateMeshAsync(id, mesh, null, MeshVertexAttributes.None, result =>
        {
            pendingRequests--;
            surface.RequestPending = false;
            if (disposed || !surfaces.TryGetValue(id, out Surface current) || current != surface)
            {
                Object.Destroy(mesh);
                return;
            }

            if (result.Status != MeshGenerationStatus.Success || mesh.vertexCount == 0)
            {
                surface.NeedsUpdate = true;
                Object.Destroy(mesh);
                return;
            }

            if (surface.Collider == null)
            {
                var body = new GameObject("Spatial surface collider");
                SceneManager.MoveGameObjectToScene(body, scene);
                surface.Collider = body.AddComponent<MeshCollider>();
            }

            Mesh previous = surface.Mesh;
            surface.Mesh = mesh;
            surface.Collider.sharedMesh = mesh;
            Object.Destroy(previous);
        });
    }

    private void RemoveSurface(MeshId id, Surface surface)
    {
        surfaces.Remove(id);
        DestroySurface(surface);
    }

    private static void DestroySurface(Surface surface)
    {
        if (surface.Collider != null)
        {
            surface.Collider.enabled = false;
            Object.Destroy(surface.Collider.gameObject);
        }
        Object.Destroy(surface.Mesh);
    }

    public void Dispose()
    {
        disposed = true;
        if (startedHere && subsystem != null && subsystem.running)
            subsystem.Stop();

        foreach (Surface surface in surfaces.Values)
            DestroySurface(surface);
        surfaces.Clear();
        if (scene.isLoaded)
            SceneManager.UnloadSceneAsync(scene);
    }
}
