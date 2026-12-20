using System.Collections;
using System.Net;
using TMPro;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;

/// <summary>Android-only LAN client for the W9 tutorial. The Editor starts its Host manually.</summary>
public sealed class QuestAutoClient : MonoBehaviour
{
    public NetworkManager manager;
    public TMP_Text statusLabel;
    public string hostIp = "CHANGE_TO_HOST_IPV4";
    public ushort port = 7777;

    private IEnumerator Start()
    {
        SetStatus($"Connection target: A\n{hostIp}:{port}");
        if (Application.isEditor || Application.platform != RuntimePlatform.Android)
        {
            SetStatus($"Editor: start Host manually\nClient target: {hostIp}:{port}");
            yield break;
        }
        if (!IPAddress.TryParse(hostIp, out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any))
        {
            SetStatus("Invalid Host IPv4\nSet A's LAN address before building.");
            yield break;
        }
        if (manager == null)
        {
            SetStatus("Manager reference is missing.");
            yield break;
        }
        while (!manager.isActiveAndEnabled) yield return null;
        if (manager.IsListening) yield break;
        var transport = manager.GetComponent<UnityTransport>();
        if (transport == null)
        {
            SetStatus("Unity Transport component is missing.");
            yield break;
        }
        transport.SetConnectionData(hostIp, port);
        manager.OnClientConnectedCallback += OnConnected;
        manager.OnClientDisconnectCallback += OnDisconnected;
        SetStatus($"Connecting to A\n{hostIp}:{port}");
        if (!manager.StartClient()) SetStatus($"Client did not start\n{hostIp}:{port}");
    }

    private void OnConnected(ulong clientId)
    {
        if (manager != null && clientId == manager.LocalClientId)
            SetStatus($"Connected to A\n{hostIp}:{port}");
    }

    private void OnDisconnected(ulong clientId)
    {
        if (manager != null && clientId == manager.LocalClientId)
            SetStatus($"Disconnected / connection failed\n{hostIp}:{port}\nRestart this app after A starts Host.");
    }

    private void SetStatus(string message)
    {
        if (statusLabel != null) statusLabel.text = message;
        Debug.Log("[QuestAutoClient] " + message);
    }

    private void OnDestroy()
    {
        if (manager == null) return;
        manager.OnClientConnectedCallback -= OnConnected;
        manager.OnClientDisconnectCallback -= OnDisconnected;
    }
}
