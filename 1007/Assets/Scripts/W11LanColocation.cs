using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meta.XR.BuildingBlocks;
using Meta.XR.MRUtilityKit;
using TMPro;
using Unity.Collections;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.Events;

/// <summary>W11: direct NGO LAN transport + Meta discovery/group SSA. No UGS matchmaking.</summary>
public sealed class W11LanColocation : MonoBehaviour
{
    public NetworkManager manager;
    public SharedSpatialAnchorCore anchors;
    public MRUK worldLock;
    public OVRCameraRig cameraRig;
    public GameObject sharedCube;
    public Material menuMaterial;
    public ushort port = 7777;
    [Tooltip("Protocol marker prevents joining unrelated nearby applications.")]
    public string sessionMarker = "W11-NGO-SSA-v1";
    public float timeoutSeconds = 90;
    [TextArea] public string status = "Choose Host on A; Join nearby on B.";
    public bool IsAligned { get; private set; }

    [Serializable] sealed class Advertisement { public string marker, ip; public int port; }
    const string ReadyMessage = "W11.AnchorReady.v1";
    Guid group;
    bool started, failed, anchorReady, loading, discovering, advertising, messageRegistered;
    float deadline;
    OVRSpatialAnchor hostAnchor;
    GameObject clientAnchorObject;
    TMP_Text statusText;
    GameObject menu;
    readonly Dictionary<Renderer, bool> renderStates = new();
    readonly Dictionary<Collider, bool> colliderStates = new();
    readonly Dictionary<OVRHand, bool> pinchStates = new();
    readonly Dictionary<Transform, LineRenderer> pointers = new();

    void Awake()
    {
        if (anchors != null)
        {
            anchors.OnAnchorCreateCompleted ??= new UnityEvent<OVRSpatialAnchor, OVRSpatialAnchor.OperationResult>();
            anchors.OnSpatialAnchorsShareToGroupCompleted ??= new UnityEvent<List<OVRSpatialAnchor>, OVRAnchor.ShareResult>();
            anchors.OnAnchorCreateCompleted.AddListener(OnCreated);
            anchors.OnSpatialAnchorsShareToGroupCompleted.AddListener(OnShared);
        }
        if (sharedCube != null)
        {
            foreach (var x in sharedCube.GetComponentsInChildren<Renderer>(true)) { renderStates[x] = x.enabled; x.enabled = false; }
            foreach (var x in sharedCube.GetComponentsInChildren<Collider>(true)) { colliderStates[x] = x.enabled; x.enabled = false; }
        }
        OVRColocationSession.ColocationSessionDiscovered += OnDiscovered;
        if (manager != null)
        {
            manager.OnClientConnectedCallback += OnClientConnected;
            manager.OnClientDisconnectCallback += OnDisconnected;
        }
    }

    IEnumerator Start()
    {
        yield return null;
        BuildMenu();
        SetStatus("A: Host / B: Join nearby\nSame Wi-Fi + internet required.\nCube stays hidden until anchor alignment.");
    }

    void SetStatus(string text) { status = text; if (statusText != null) statusText.text = text; Debug.Log("[W11] " + text); }
    bool CanStart()
    {
        if (started) return false;
        if (Application.platform != RuntimePlatform.Android) { SetStatus("Colocation requires a physical Quest.\nEditor is for setup / build only."); return false; }
        if (manager == null || anchors == null || worldLock == null || cameraRig == null || sharedCube == null)
        { SetStatus("Missing scene references. Run W11 setup audit."); return false; }
        if (manager.IsListening) { SetStatus("Another network startup already ran.\nDisable the old QuestAutoClient."); return false; }
        started = true; deadline = Time.realtimeSinceStartup + timeoutSeconds; return true;
    }

    public async void Host()
    {
        if (!CanStart()) return;
        try
        {
            var ip = GetLanIp();
            manager.GetComponent<UnityTransport>().SetConnectionData(ip, port, "0.0.0.0");
            if (!manager.StartHost()) { Fail("NGO Host did not start."); return; }
            RegisterMessages();
            SetStatus("Host started: " + ip + ":" + port + "\nCreating Meta colocation group...");
            var metadata = Encoding.UTF8.GetBytes(JsonUtility.ToJson(new Advertisement { marker = sessionMarker, ip = ip, port = port }));
            var result = await OVRColocationSession.StartAdvertisementAsync(metadata);
            if (failed || !this) { if (result.Success) await OVRColocationSession.StopAdvertisementAsync(); return; }
            if (!result.Success) { Fail("Discovery advertisement: " + result.Status); return; }
            advertising = true; group = result.Value;
            SetStatus("Creating and saving alignment anchor...");
            anchors.InstantiateSpatialAnchor(null, Vector3.zero, Quaternion.identity);
        }
        catch (Exception e) { Fail(e.Message); }
    }

    public async void JoinNearby()
    {
        if (!CanStart()) return;
        try
        {
            discovering = true;
            SetStatus("Searching nearby W11 Host...\nA must press Host first.");
            var result = await OVRColocationSession.StartDiscoveryAsync();
            if (!result.Success) Fail("Nearby discovery: " + result.Status);
        }
        catch (Exception e) { Fail(e.Message); }
    }

    async void OnDiscovered(OVRColocationSession.Data data)
    {
        if (!discovering || failed) return;
        Advertisement ad;
        try { ad = JsonUtility.FromJson<Advertisement>(Encoding.UTF8.GetString(data.Metadata)); }
        catch { return; }
        if (ad == null || ad.marker != sessionMarker || ad.port != port || !IPAddress.TryParse(ad.ip, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)) return;
        discovering = false; group = data.AdvertisementUuid;
        try
        {
            await OVRColocationSession.StopDiscoveryAsync();
            if (failed || !this) return;
            manager.GetComponent<UnityTransport>().SetConnectionData(ad.ip, port);
            if (!manager.StartClient()) { Fail("NGO Client did not start."); return; }
            RegisterMessages();
            SetStatus("Connecting to Quest Host\n" + ad.ip + ":" + port + "\nWaiting for shared anchor readiness...");
        }
        catch (Exception e) { Fail(e.Message); }
    }

    void RegisterMessages()
    {
        if (messageRegistered) return;
        manager.CustomMessagingManager.RegisterNamedMessageHandler(ReadyMessage, OnReadyMessage);
        messageRegistered = true;
    }
    void OnClientConnected(ulong id)
    {
        if (manager.IsServer && anchorReady && id != manager.LocalClientId) SendReady(id);
    }
    void OnDisconnected(ulong id)
    {
        if (!failed && !manager.IsServer && id == manager.LocalClientId) Fail("NGO disconnected. Check Wi-Fi isolation / Host.\nClose and reopen this app to retry.");
    }
    void OnCreated(OVRSpatialAnchor anchor, OVRSpatialAnchor.OperationResult result)
    {
        if (failed || !started || !manager.IsHost) return;
        if (result != OVRSpatialAnchor.OperationResult.Success || anchor == null) { Fail("Anchor create/save: " + result); return; }
        hostAnchor = anchor;
        SetStatus("Sharing single anchor with group...\nInternet / Enhanced Spatial Services required.");
        anchors.ShareSpatialAnchors(new List<OVRSpatialAnchor> { anchor }, group);
    }
    void OnShared(List<OVRSpatialAnchor> shared, OVRAnchor.ShareResult result)
    {
        if (failed || !manager.IsHost) return;
        if (result != OVRAnchor.ShareResult.Success) { Fail("Share anchor: " + result); return; }
        Debug.Log($"[W11] Shared anchor {hostAnchor.Uuid} with group {group}.");
        worldLock.SetCustomWorldLockAnchor(hostAnchor, Pose.identity);
        anchorReady = true;
        foreach (var id in manager.ConnectedClientsIds) if (id != manager.LocalClientId) SendReady(id);
        StartCoroutine(ShowAlignedContent("Host anchor shared.\nB can join nearby.\nPhysical alignment still needs two-headset verification."));
    }
    void SendReady(ulong id)
    {
        using var writer = new FastBufferWriter(64, Allocator.Temp);
        writer.WriteValueSafe(new FixedString64Bytes(group.ToString()));
        manager.CustomMessagingManager.SendNamedMessage(ReadyMessage, id, writer, NetworkDelivery.ReliableSequenced);
    }
    async void OnReadyMessage(ulong sender, FastBufferReader reader)
    {
        if (failed || manager.IsServer || sender != NetworkManager.ServerClientId || loading) return;
        reader.ReadValueSafe(out FixedString64Bytes value);
        if (!Guid.TryParse(value.ToString(), out var readyGroup) || readyGroup != group) { Fail("Host group differs from discovered group."); return; }
        loading = true;

        try
        {
            SetStatus("NGO connected. Downloading shared anchor...");
            Debug.Log($"[W11] Loading shared anchors for group {group}.");
            var unboundAnchors = new List<OVRSpatialAnchor.UnboundAnchor>();
            var result = await OVRSpatialAnchor.LoadUnboundSharedAnchorsAsync(group, unboundAnchors);
            if (!this || failed) return;
            if (!result.Success) { Fail("Download shared anchor: " + result.Status); return; }
            if (unboundAnchors.Count != 1)
            { Fail($"Download returned {unboundAnchors.Count} anchors; expected one."); return; }

            var unboundAnchor = unboundAnchors[0];
            SetStatus("Anchor downloaded. Localizing...\nLook around the Host's area.");
            Debug.Log($"[W11] Localizing anchor {unboundAnchor.Uuid}.");
            if (!unboundAnchor.Localized)
            {
                var localized = await unboundAnchor.LocalizeAsync(Math.Max(1, deadline - Time.realtimeSinceStartup));
                if (!this || failed) return;
                if (!localized) { Fail("Localization failed. Look around the Host's area and retry."); return; }
            }

            // Meta XR 207's group-load helper requires a non-null prefab. Bind the anchor directly.
            SetStatus("Anchor localized. Binding and applying World Lock...");
            clientAnchorObject = new GameObject("W11 Client Shared Spatial Anchor");
            if (unboundAnchor.TryGetPose(out var pose))
                clientAnchorObject.transform.SetPositionAndRotation(pose.position, pose.rotation);
            var clientAnchor = clientAnchorObject.AddComponent<OVRSpatialAnchor>();
            unboundAnchor.BindTo(clientAnchor);
            worldLock.SetCustomWorldLockAnchor(clientAnchor, Pose.identity);
            StartCoroutine(ShowAlignedContent("Shared anchor localized; world lock applied.\nVerify both people see the SAME physical point.\nThen try moving the cube in both directions."));
        }
        catch (Exception e)
        {
            if (!this || failed) return;
            Debug.LogException(e, this);
            Fail($"{status.Split('\n')[0]}\n{e.GetType().Name}: {e.Message}");
        }
    }
    IEnumerator ShowAlignedContent(string text)
    {
        yield return null; yield return null;
        var worldLockDeadline = Time.realtimeSinceStartup + 10;
        while (!failed && !worldLock.IsWorldLockActive && Time.realtimeSinceStartup < worldLockDeadline) yield return null;
        if (failed) yield break;
        if (!worldLock.IsWorldLockActive) { Fail("SDK world lock did not become active."); yield break; }
        IsAligned = true;
        foreach (var x in renderStates) if (x.Key) x.Key.enabled = x.Value;
        foreach (var x in colliderStates) if (x.Key) x.Key.enabled = x.Value;
        SetStatus(text);
        // Keep the local status board in front of the wearer after tracking-space alignment.
        PlaceMenu();
    }
    void Fail(string reason)
    {
        if (failed) return;
        failed = true; IsAligned = false;
        if (clientAnchorObject) Destroy(clientAnchorObject);
        foreach (var x in renderStates) if (x.Key) x.Key.enabled = false;
        foreach (var x in colliderStates) if (x.Key) x.Key.enabled = false;
        SetStatus("FAILED: " + reason + "\nCheck permissions / internet. Restart app to retry.");
        if (manager != null && manager.IsListening) manager.Shutdown();
        StopMetaSession();
    }
    async void StopMetaSession()
    {
        try
        {
            if (advertising) { advertising = false; await OVRColocationSession.StopAdvertisementAsync(); }
            if (discovering) { discovering = false; await OVRColocationSession.StopDiscoveryAsync(); }
        }
        catch (Exception e) { Debug.LogWarning("[W11] Session cleanup: " + e.Message); }
    }
    static string GetLanIp()
    {
        // A connected UDP socket selects the active IPv4 route; no datagram is sent.
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect("8.8.8.8", 53);
        return ((IPEndPoint)socket.LocalEndPoint).Address.ToString();
    }
    void Update()
    {
        if (started && !failed && !IsAligned && Time.realtimeSinceStartup > deadline)
            Fail($"Timed out. Last stage: {status.Split('\n')[0]}");
        if (menu == null) return;
        if (started) { foreach (var line in pointers.Values) if (line) line.enabled = false; return; }
        // XR reports its first head pose after Start; keep the startup menu at eye height.
        PlaceMenu();
        foreach (var line in pointers.Values) if (line) line.enabled = false;
        if (cameraRig != null)
        {
            if (OVRInput.GetActiveController() != OVRInput.Controller.Hands)
            {
                TryPress(cameraRig.rightControllerAnchor, OVRInput.GetDown(OVRInput.RawButton.RIndexTrigger));
                TryPress(cameraRig.leftControllerAnchor, OVRInput.GetDown(OVRInput.RawButton.LIndexTrigger));
            }
            foreach (var hand in cameraRig.GetComponentsInChildren<OVRHand>(true))
            {
                bool pinch = hand.IsTracked && hand.GetFingerIsPinching(OVRHand.HandFinger.Index);
                pinchStates.TryGetValue(hand, out var previous);
                if (hand.IsPointerPoseValid) TryPress(hand.PointerPose, pinch && !previous);
                pinchStates[hand] = pinch;
            }
        }
    }
    void TryPress(Transform pointer, bool press)
    {
        if (pointer == null || started) return;
        bool hitButton = Physics.Raycast(pointer.position, pointer.forward, out var hit, 4, 1 << 5, QueryTriggerInteraction.Collide);
        if (!pointers.TryGetValue(pointer, out var line))
        {
            var go = new GameObject("W11 menu pointer"); go.transform.SetParent(menu.transform, false);
            line = go.AddComponent<LineRenderer>(); line.sharedMaterial = menuMaterial; line.startWidth = .003f; line.endWidth = .003f; line.positionCount = 2; pointers[pointer] = line;
        }
        line.enabled = true; line.SetPosition(0, pointer.position); line.SetPosition(1, hitButton ? hit.point : pointer.position + pointer.forward * 2);
        if (!press || !hitButton) return;
        if (hit.collider.name == "W11_HostButton") Host();
        if (hit.collider.name == "W11_JoinButton") JoinNearby();
    }
    void BuildMenu()
    {
        menu = new GameObject("W11 local Host-Join menu");
        statusText = Label("Status", "", new Vector3(0, .14f, 0), new Vector2(.92f, .42f), .065f);
        Button("W11_HostButton", "A: HOST", -.25f);
        Button("W11_JoinButton", "B: JOIN NEARBY", .25f);
        Label("InputHint", "Aim + index trigger / hand pointer + pinch", new Vector3(0, -.31f, 0), new Vector2(1, .12f), .038f);
        PlaceMenu();
    }
    TMP_Text Label(string name, string text, Vector3 position, Vector2 size, float fontSize)
    {
        var go = new GameObject(name); go.transform.SetParent(menu.transform, false); go.transform.localPosition = position;
        var tmp = go.AddComponent<TextMeshPro>(); tmp.text = text; tmp.fontSize = fontSize * 10; tmp.alignment = TextAlignmentOptions.Center;
        tmp.rectTransform.sizeDelta = size; tmp.color = Color.white; tmp.enableWordWrapping = true;
        return tmp;
    }
    void Button(string name, string text, float x)
    {
        var button = GameObject.CreatePrimitive(PrimitiveType.Cube); button.name = name; button.layer = 5;
        button.transform.SetParent(menu.transform, false); button.transform.localPosition = new Vector3(x, -.17f, .035f); button.transform.localScale = new Vector3(.46f, .15f, .04f);
        button.GetComponent<Renderer>().sharedMaterial = menuMaterial;
        Label(name + " label", text, new Vector3(x, -.17f, 0), new Vector2(.44f, .13f), .055f);
    }
    void PlaceMenu()
    {
        if (menu == null || Camera.main == null) return;
        var head = Camera.main.transform;
        var forward = Vector3.ProjectOnPlane(head.forward, Vector3.up).normalized;
        if (forward.sqrMagnitude < .5f) forward = Vector3.forward;
        menu.transform.SetPositionAndRotation(head.position + forward * 1.3f + Vector3.down * .05f, Quaternion.LookRotation(forward));
    }
    void OnDestroy()
    {
        OVRColocationSession.ColocationSessionDiscovered -= OnDiscovered;
        if (manager != null)
        {
            manager.OnClientConnectedCallback -= OnClientConnected;
            manager.OnClientDisconnectCallback -= OnDisconnected;
            if (messageRegistered && manager.CustomMessagingManager != null) manager.CustomMessagingManager.UnregisterNamedMessageHandler(ReadyMessage);
        }
        if (anchors != null)
        {
            anchors.OnAnchorCreateCompleted.RemoveListener(OnCreated);
            anchors.OnSpatialAnchorsShareToGroupCompleted.RemoveListener(OnShared);
        }
        StopMetaSession();
        if (clientAnchorObject) Destroy(clientAnchorObject);
        if (menu) Destroy(menu);
    }
}
