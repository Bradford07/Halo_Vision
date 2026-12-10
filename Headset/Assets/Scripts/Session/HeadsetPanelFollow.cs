using UnityEngine;

// Keeps the controls readable without attaching their motion to every head movement.
[DisallowMultipleComponent]
public sealed class HeadsetPanelFollow : MonoBehaviour
{
    [SerializeField] private Camera viewCamera;
    [SerializeField, Min(0.6f)] private float distanceMeters = 1.9f;
    [SerializeField] private float verticalOffsetMeters = -0.1f;
    [SerializeField, Range(1f, 30f)] private float recenterAngleDegrees = 8f;
    [SerializeField, Min(0.05f)] private float recenterDistanceMeters = 0.3f;
    [SerializeField, Min(0.05f)] private float followTimeSeconds = 0.35f;

    private bool hasPlacedPanel;
    private bool recentering;
    private Vector3 heading = Vector3.forward;

    private void LateUpdate()
    {
        if (viewCamera == null)
            return;

        Transform head = viewCamera.transform;
        Vector3 horizontal = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (horizontal.sqrMagnitude > 0.001f)
            heading = horizontal.normalized;

        // Limit pitch near straight up or down so the panel stays upright.
        float vertical = Mathf.Clamp(head.forward.y, -0.85f, 0.85f);
        Vector3 forward = heading * Mathf.Sqrt(1f - vertical * vertical) + Vector3.up * vertical;
        Vector3 targetOffset = forward * distanceMeters + Vector3.up * verticalOffsetMeters;
        float targetDistance = targetOffset.magnitude;

        if (!hasPlacedPanel)
        {
            SetPanelPose(head.position, targetOffset);
            hasPlacedPanel = true;
            return;
        }

        Vector3 offset = transform.position - head.position;
        float distance = offset.magnitude;
        float angle = Vector3.Angle(offset, targetOffset);
        float distanceError = Mathf.Abs(distance - targetDistance);

        if (!recentering)
        {
            if (angle <= recenterAngleDegrees && distanceError <= recenterDistanceMeters)
                return;

            recentering = true;
        }

        if (angle < 0.5f && distanceError < 0.01f)
        {
            recentering = false;
            return;
        }

        float step = 1f - Mathf.Exp(-Time.unscaledDeltaTime / followTimeSeconds);
        Vector3 direction = distance > 0.01f
            ? Vector3.Slerp(offset / distance, targetOffset / targetDistance, step)
            : targetOffset / targetDistance;

        // Swing around the viewer during large turns instead of sliding through them.
        float nextDistance = Mathf.Max(0.6f, Mathf.Lerp(distance, targetDistance, step));
        SetPanelPose(head.position, direction * nextDistance);
    }

    private void SetPanelPose(Vector3 headPosition, Vector3 offset)
    {
        transform.SetPositionAndRotation(
            headPosition + offset, Quaternion.LookRotation(offset, Vector3.up));
    }
}
