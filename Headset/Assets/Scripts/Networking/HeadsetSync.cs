// Author: Cal Peters
// Syncronize the headset with the backend for the guide app in order to control
// displays on the headset remotely. Handles the network and requests to backend.

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Networking;
using TMPro;

public class HeadsetSync : MonoBehaviour
{
    // [SerializeField] allows private variable to be viewable inside inspector for quick access/changes for demo
    // Azure backend address
    [SerializeField]
    private string serverUrl = "";

    // Temporary pairing code entered throught the inspector
    // For the prototype, the headset claims this code at startup
    [SerializeField]
    private string pairingCode = "";

    // Connection states
    private bool isPaired = false;
    private string deviceToken = "";
    private bool isConnected = false;
    private string connectionStatus = "Backend: Not connected";

    // Where the device token is saved on the headset
    // Pairing survives app restart
    private const string TokenKey = "HaloVision.DeviceToken";

    // Display backend and pairing status in the headset
    public TextMeshProUGUI connectionStatusText;

    //Control the standby and camera preview panels
    public SessionController sessionController;

    // the mask color chosen on the app
    public RawImage maskDisplay;

    // Previous overlay color saved for when offline
    private const string ColorKey = "HaloVision.OverlayColor";

    // Only re-apply the profile after something is changed
    private int lastProfileVersion = -1;

    // Public Accessors ----------------------------------------------------------------------------------------------------------
    public string GetConnectionStatus()
    {
        return connectionStatus;
    }

    public bool IsConnected()
    {
        return isConnected;
    }

    // Initializations -----------------------------------------------------------------------------------------------------------
    void Start()
    {
        //Use the last received color
        ApplyOverlayColor(PlayerPrefs.GetString(ColorKey, ""));

        // Display initial status 
        UpdateStatusDisplay();

        // Begin backend connection and pairing
        StartCoroutine(InitializeConnection());
    }

    private IEnumerator InitializeConnection()
    {
        // Check backend availability through health check
        yield return StartCoroutine(CheckServerHealth());

        // Reuse the token from previous pairing
        string savedToken = PlayerPrefs.GetString(TokenKey, "");

        if (!string.IsNullOrEmpty(savedToken))
        {
            deviceToken = savedToken;
            isPaired = true;
            connectionStatus = "Pairing: Using saved pairing";
            UpdateStatusDisplay();

            StartCoroutine(PollGuidanceState());
        }

        //Temp Initial code pairing
        else if(isConnected && !string.IsNullOrEmpty(pairingCode))
        {
            yield return StartCoroutine(SendPairingRequest());
        }

    }
    
    // Backend Connections -----------------------------------------------------------------------------------------------------------
    // Public method to check backend availability
    public void CheckConnection()
    {
        StartCoroutine(CheckServerHealth());
    }

    // Public method to request a pairing token based on the input code
    public void ClaimPairingCode()
    {
        StartCoroutine(SendPairingRequest());
    }

    private IEnumerator SendPairingRequest()
    {
        // Check to see if server URL or pairing code is missing
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(pairingCode))
        {
            // Display missing inputs
            connectionStatus = "Pairing: Missing URL or code";
            UpdateStatusDisplay();
            yield break;
        }

        // URL and pairing code exist so begin connecting
        connectionStatus = "Pairing: Connecting...";
        UpdateStatusDisplay();

        // Append pairing path request to URL
        string url = serverUrl.TrimEnd('/') + "/api/pairing/claim";

        // Create the JSON request body.
        PairingClaimRequest pairingRequest = new PairingClaimRequest
        {
            code = pairingCode.Trim().ToUpperInvariant()
        };

        // Convert request object inot JSON text
        string json = JsonUtility.ToJson(pairingRequest);

        // Create POST request using Unity's Web request call
        using (UnityWebRequest request = new UnityWebRequest(url, "POST"))
        {
            // Encode the JSON as bytes for the HTTP request body
            byte[] body = System.Text.Encoding.UTF8.GetBytes(json);

            request.uploadHandler = new UploadHandlerRaw(body);
            request.downloadHandler = new DownloadHandlerBuffer();

            // Tell ASP.NET that the request body is JSON
            request.SetRequestHeader("Content-Type", "application/json");

            // Time to wait for reply until timing out
            request.timeout = 30;

            // Send request and wait for response
            yield return request.SendWebRequest();

            if(request.result == UnityWebRequest.Result.Success)
            {
                // Deserialize Azure's JSON response
                PairingClaimResponse response = JsonUtility.FromJson<PairingClaimResponse>(request.downloadHandler.text);

                // A valid token confirms the pairing succeeded
                if(response != null && !string.IsNullOrEmpty(response.token))
                {
                    deviceToken = response.token;

                    // Save code for future launches
                    PlayerPrefs.SetString(TokenKey, deviceToken);
                    PlayerPrefs.Save();

                    isPaired = true;

                    connectionStatus = "Pairing: Successful!";
                    
                    // Start checking Azure for guidance commands
                    StartCoroutine(PollGuidanceState());
                }
                else
                {
                    isPaired = false;
                    connectionStatus = "Pairing: Invalid response";
                }
            }
            else
            {
                connectionStatus = "Pairing: " + request.error;
            }

            UpdateStatusDisplay();
        }
    }

    private IEnumerator CheckServerHealth()
    {
        // Must have a server URL before sending requests
        if(string.IsNullOrWhiteSpace(serverUrl))
        {
            isConnected = false;
            connectionStatus = "Backend: URL not configured";
            UpdateStatusDisplay();
            yield break;
        }

        connectionStatus = "Backend: Connecting...";
        UpdateStatusDisplay();

        // Check health endpoint to confirm Azure is reachable
        string url = serverUrl.TrimEnd('/') + "/health";

        using(UnityWebRequest request = UnityWebRequest.Get(url))
        {
            request.timeout = 20;

            // Wait for the HTTP request without blocking Unity
            yield return request.SendWebRequest();

            // Check request result
            if(request.result == UnityWebRequest.Result.Success)
            {
                isConnected = true;
                connectionStatus = "Backend: Connected";
            }
            else
            {
                isConnected = false;
                connectionStatus = "Backend: " + request.error;
            }
            UpdateStatusDisplay();
        }
    }

    // Guidance State Synchronization ------------------------------------------------------------------------------------------------------
    private IEnumerator PollGuidanceState()
    {
        int pollCount = 0;

        // Continue polling while the headset is paired and has a valid device token
        while(isPaired && !string.IsNullOrEmpty(deviceToken))
        {
            string url = serverUrl.TrimEnd('/') + "/api/devices/guidance";

            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                // Authenticate using the token received during pairing
                request.SetRequestHeader("Authorization", "Bearer " + deviceToken);

                request.timeout = 10;

                yield return request.SendWebRequest();

                if (request.result == UnityWebRequest.Result.Success)
                {
                    GuidanceResponse response = JsonUtility.FromJson<GuidanceResponse>(request.downloadHandler.text);

                    if (response != null && sessionController != null)
                    {
                        // Change panels when teh local state differs from the stored Azure state
                        if (response.active && !sessionController.IsGuidanceActive())
                        {
                            sessionController.StartGuidance();
                        }
                        else if (!response.active && sessionController.IsGuidanceActive())
                        {
                            sessionController.StopGuidance();
                        }
                    }
                }
                else if(request.responseCode == 401)
                {
                    ForgetPairing();
                    connectionStatus = "Pairing: Saved pairing rejected, new code needed";
                    UpdateStatusDisplay();
                    yield break;
                }
            }
            // Check for profile changes every other poll.
            if(pollCount % 2 == 0)
                yield return StartCoroutine(FetchProfile());
            pollCount++;

            // Wait two seconds before checking again
            yield return new WaitForSeconds(2f);
        }
    }

    private IEnumerator FetchProfile()
    {
        string url = serverUrl.TrimEnd('/') + "/api/profile";

        using (UnityWebRequest request = UnityWebRequest.Get(url))
        {
            request.SetRequestHeader("Authorization", "Bearer " + deviceToken);
            request.timeout = 10;

            yield return request.SendWebRequest();

            if(request.result != UnityWebRequest.Result.Success)
                yield break;

            ProfileResponse profile = JsonUtility.FromJson<ProfileResponse>(request.downloadHandler.text);

            // Break if there was no update
            if(profile == null || profile.version == lastProfileVersion)
                yield break;

            if (ApplyOverlayColor(profile.overlayColor))
            {
                PlayerPrefs.SetString(ColorKey, profile.overlayColor);
                PlayerPrefs.Save();
            }
        }
    }

    // Turn a hex color into the masks color
    private bool ApplyOverlayColor(string hex)
    {
        if(maskDisplay == null || string.IsNullOrEmpty(hex))
            return false;

        if(!ColorUtility.TryParseHtmlString(hex, out Color color))
            return false;

        // Keep the mask transparency, only change color
        color.a = maskDisplay.color.a;
        maskDisplay.color = color;
        return true;
    }

    public void ForgetPairing()
    {
        PlayerPrefs.DeleteKey(TokenKey);
        PlayerPrefs.Save();
        deviceToken = "";
        isPaired = false;
    }


    // Status Display --------------------------------------------------------------------------------------------------------------------
    private void UpdateStatusDisplay()
    {
        if(connectionStatusText != null)
        {
            connectionStatusText.text = connectionStatus;
        }
    }
}

// API Data Classes ----------------------------------------------------------------------------------------------------------------------
// Request body sent when claiming a pairing code
[System.Serializable]
public class PairingClaimRequest
{
    public string code;
}

// Response returned by Azure after a successful pairing
[System.Serializable]
public class PairingClaimResponse
{
    public string token;
    public int deviceId;
    public int profileId;
}

// Current guidance state returned by Azure
[System.Serializable]
public class GuidanceResponse
{
    public bool active;
}

// The parts of the athlete profile the headset uses (returned by GET /api/profile)
// JsonUtility ignores the other fields in the response
[System.Serializable]
public class ProfileResponse
{
    public string overlayColor;
    public int version;
}