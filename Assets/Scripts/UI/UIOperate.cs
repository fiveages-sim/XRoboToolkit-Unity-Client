using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using Robot;
using Robot.Conf;
using Unity.XR.PICO.TOBSupport;
using Unity.XR.PXR;
using UnityEngine;
using UnityEngine.Android;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;
using UnityEngine.UI;

public class UIOperate : MonoBehaviour
{
    private enum UsbLinkMode
    {
        None = 0,
        /// <summary>Pico 4UE / enterprise USB share: 192.168.10.30 ↔ 192.168.10.40.</summary>
        EnterpriseTether = 1,
        /// <summary>Pico 4U / no tether permission: adb reverse → 127.0.0.1.</summary>
        AdbReverse = 2
    }

    private const string UsbTetheringLocalAddress = "192.168.10.30";
    private const string UsbTetheringClientAddress = "192.168.10.40";
    private const string PreferUsbPrefsKey = "UIOperate.PreferUsb";
    private const float AutoConnectRetrySeconds = 2.0f;
    private const float UsbTetheringStatusIntervalSeconds = 3.0f;
    private const float LocalAddressProbeSeconds = 1.0f;
    private const int UsbAddressMissesBeforeRestart = 2;
    private const int UsbTetherRecoveriesBeforeAdbFallback = 2;

    public Text SN;
    public Text LocalIP;
    public Text TargetIP;
    public Text TrackNum;
    public Toggle HeadTog;
    public Toggle ControllerTog;
    public Toggle HandTrackingTog;
    public Toggle SendTog;
    public Toggle AcontrolerTog;
    public Dropdown bodyModeDrop;
    public TcpHandler TcpHandler;
    public Text BodyInfo;
    public Toggle HighAccuracy;
    public Text Version;
    public Button ReconnectBtn;
    public Toggle NetshareTog;

    public GameObject Simulator;
    public GameObject CameraObj;
    public GameObject IpInputDialog;
    public GameObject ExtDevPanel;
    public InputActionProperty SendDataAction;

    [Space(30)] [Header("Refactoring")] public VideoSourceManager videoSource;
    public VideoSourceConfigManager sourceConfig => videoSource.videoSourceConfigManager;

    public Dropdown videoSourceDropdown;

    /// <summary>True when Adb Prefer USB is checked (community / no USB tether).</summary>
    public bool PreferUsbEnabled =>
        _usbLinkMode == UsbLinkMode.AdbReverse && NetshareTog != null && NetshareTog.isOn;

    private bool _enterpriseServiceBound;
    private bool _usbNetworkingConfigured;
    private bool _usbNetworkingConfigurationInProgress;
    private bool _usbTetheringRecoveryInProgress;
    private UsbLinkMode _usbLinkMode = UsbLinkMode.None;
    private float _nextAutoConnectTime;
    private float _nextUsbTetheringStatusTime;
    private float _nextLocalAddressProbeTime;
    private bool _usbLocalAddressPresent;
    private int _usbAddressMisses;
    private int _usbTetherRecoveryCount;

    // Start is called before the first frame update
    private void Awake()
    {
#if UNITY_EDITOR
        if (Simulator != null)
        {
            Simulator.SetActive(true);
        }
#endif
        // ReconnectBtn.gameObject.SetActive(false);

        bodyModeDrop.onValueChanged.AddListener(OnBodyModeDrop);
        HeadTog.onValueChanged.AddListener(OnHeadTog);
        ControllerTog.onValueChanged.AddListener(OnControllerTog);
        HandTrackingTog.onValueChanged.AddListener(OnHandTrackingTog);

        SendTog.onValueChanged.AddListener(OnSendTog);
        Version.text = "v: " + Application.version;
        HighAccuracy.gameObject.SetActive(bodyModeDrop.value > 0);
        NetshareTog.onValueChanged.AddListener(OnNetShareTog);
        HighAccuracy.onValueChanged.AddListener(OnHighAccuracy);
        ReconnectBtn.onClick.AddListener(OnReconnectBtn);
        MotionTrackerConnectionCache.EnsureSubscribed();
        ApplyTrackingPanelState();
        // Provisional unique SN until enterprise bind supplies EQUIPMENT_SN.
        // Avoid a shared "TestDevice" placeholder that collides across headsets.
        SetDeviceSN(BuildProvisionalDeviceSn());

        // Same enterprise APK, SKU-split wired path (Quest-style on consumer 4U):
        //   Pico 4U  → Prefer USB / 127.0.0.1 (adb reverse), toggle visible immediately
        //   Pico 4UE → USB shared network 192.168.10.x after enterprise bind
        if (!Utils.SupportsEnterpriseUsbTether())
        {
            EnableAdbUsbMode("consumer Pico 4U SKU");
        }
        else if (NetshareTog != null)
        {
            // B-end USB share: hidden until enterprise bind configures tether.
            NetshareTog.gameObject.SetActive(false);
        }

        bool intEnterprise = PXR_Enterprise.InitEnterpriseService();
        Debug.Log("---InitEnterpriseService :" + intEnterprise);
        PXR_Enterprise.BindEnterpriseService(OnBindEnterpriseService);

        // if (CameraObj != null)
        // {
        //     CameraObj.SetActive(false);
        // }

        AndroidProxy.CallBack += OnAndroidCallBack;
        // Refactoring
        sourceConfig.OnInitialized += OnSourceConfigOnOnInitialized;
        // Initialize video source configuration
        sourceConfig.Initialize();
    }

    private void OnSourceConfigOnOnInitialized()
    {
        // Update videoSourceDropdown options
        print("OnSourceConfigOnOnInitialized");
        videoSourceDropdown.ClearOptions();
        videoSourceDropdown.AddOptions(sourceConfig.GetVideoSourceNames());
    }

    private void OnAndroidCallBack(string key, string value)
    {
        if (key == "RequestPermissionsBack")
        {
            if (value == "0")
            {
                if (CameraObj != null)
                {
                    CameraObj.SetActive(true);
                }
            }
            else
            {
                Toast.Show("Permission denied!");
            }
        }
    }

    private void OnReconnectBtn()
    {
        // Prefer USB (adb): Connect → 127.0.0.1 without Enter IP.
        if (PreferUsbEnabled)
        {
            TcpConnect(UsbAdbTeleop.LoopbackAddress);
            return;
        }

        TcpHandler.Reconnect();
    }

    public void TcpConnect(string ip)
    {
        TargetIP.text = FormatTargetIpLabel(ip);
        ReconnectBtn.gameObject.SetActive(true);
        if (ip == UsbTetheringClientAddress)
        {
            TcpHandler.Connect(ip, UsbTetheringLocalAddress);
        }
        else
        {
            TcpHandler.Connect(ip);
        }
        ConnectSuccess();
    }

    public void ConnectSuccess()
    {
        TargetIP.text = FormatTargetIpLabel(TcpHandler.GetTargetIP);
    }

    private static string FormatTargetIpLabel(string ip)
    {
        if (UsbAdbTeleop.IsLoopback(ip))
        {
            return "PC Service: " + UsbAdbTeleop.LoopbackAddress + " (USB)";
        }

        if (ip == UsbTetheringClientAddress)
        {
            return "PC Service: " + UsbTetheringClientAddress + " (USB tether)";
        }

        return "PC Service: " + ip;
    }

    private void OnBindEnterpriseService(bool bind)
    {
        Debug.Log("OnBindEnterpriseService " + bind);
        _enterpriseServiceBound = bind;
        EnterpriseCollectionRecorder.NotifyEnterpriseServiceBound(bind);

        if (bind)
        {
            string sn = PXR_Enterprise.StateGetDeviceInfo(SystemInfoEnum.EQUIPMENT_SN);
            if (!string.IsNullOrWhiteSpace(sn))
            {
                SetDeviceSN(sn.Trim());
            }
        }

        // Consumer 4U already chose Quest Prefer USB in Awake — keep that path.
        // Enterprise bind may still succeed for tracking/collection panels.
        if (_usbLinkMode == UsbLinkMode.AdbReverse)
        {
            Debug.Log("USB link stays AdbReverse (Prefer USB); skip USB tether configure.");
            return;
        }

        if (!bind)
        {
            // Unexpected on 4UE: fall back to Quest Prefer USB.
            EnableAdbUsbMode("Enterprise service not bound");
            return;
        }

        if (_usbNetworkingConfigured)
        {
            return;
        }

        _usbNetworkingConfigured = true;
        if (NetshareTog != null)
        {
            NetshareTog.gameObject.SetActive(true);
            ApplyNetshareToggleLabel(enterpriseTether: true);
        }

        _nextUsbTetheringStatusTime =
            Time.realtimeSinceStartup + UsbTetheringStatusIntervalSeconds;
        StartCoroutine(ConfigureUsbNetworking());
    }

    /// <summary>
    /// Pico 4U (consumer): Quest-style Prefer USB → 127.0.0.1 (adb reverse).
    /// Same enterprise APK; PC Service / Netshare UI matches Quest.
    /// </summary>
    private void EnableAdbUsbMode(string reason)
    {
        if (_usbLinkMode == UsbLinkMode.AdbReverse)
        {
            return;
        }

        Debug.LogWarning("USB link → AdbReverse (Prefer USB): " + reason);
        _usbLinkMode = UsbLinkMode.AdbReverse;
        _usbNetworkingConfigured = true;
        _usbNetworkingConfigurationInProgress = false;
        _usbTetheringRecoveryInProgress = false;
        _usbTetherRecoveryCount = 0;

        if (NetshareTog != null)
        {
            NetshareTog.gameObject.SetActive(true);
            ApplyNetshareToggleLabel(enterpriseTether: false);
            // Default Prefer USB on — same as Quest wired teleop.
            bool preferUsb = PlayerPrefs.GetInt(PreferUsbPrefsKey, 1) == 1;
            NetshareTog.SetIsOnWithoutNotify(preferUsb);
        }

        LogWindow.Info(
            "Prefer USB (adb): " + reason + " → " +
            UsbAdbTeleop.LoopbackAddress + " reverse tcp:" +
            UsbAdbTeleop.PosePort + " / camera :" + UsbAdbTeleop.CameraCommandPort +
            " + forward :" + UsbAdbTeleop.CameraVideoPort + ".");

        _nextAutoConnectTime = 0f;
    }

    private void ApplyNetshareToggleLabel(bool enterpriseTether)
    {
        if (NetshareTog == null)
        {
            return;
        }

        string label = enterpriseTether
            ? "Shared network (connect USB first)"
            : "Prefer USB (adb reverse)";

        Text uiText = NetshareTog.GetComponentInChildren<Text>(true);
        if (uiText != null)
        {
            uiText.text = label;
        }
    }

    private static string BuildProvisionalDeviceSn()
    {
        string id = SystemInfo.deviceUniqueIdentifier;
        if (!string.IsNullOrEmpty(id) && id != SystemInfo.unsupportedIdentifier)
        {
            return id.Length > 32 ? id.Substring(0, 32) : id;
        }

        string model = string.IsNullOrEmpty(SystemInfo.deviceModel) ? "PICO" : SystemInfo.deviceModel.Replace(" ", "");
        string fallback = "PICO-" + model;
        return fallback.Length > 32 ? fallback.Substring(0, 32) : fallback;
    }

    private IEnumerator ConfigureUsbNetworking()
    {
        _usbNetworkingConfigurationInProgress = true;
        string currentLocal = PXR_Enterprise.GetUsbTetheringStaticIPLocal();
        string currentClient = PXR_Enterprise.GetUsbTetheringStaticIPClient();
        bool addressesChanged = currentLocal != UsbTetheringLocalAddress ||
                                currentClient != UsbTetheringClientAddress;

        Debug.Log($"USB tethering static IP before: local={currentLocal}, client={currentClient}");
        int result = PXR_Enterprise.SetUsbTetheringStaticIP(
            UsbTetheringLocalAddress, UsbTetheringClientAddress);
        Debug.Log($"SetUsbTetheringStaticIP result={result}, addressesChanged={addressesChanged}");
        if (result != 0 && addressesChanged)
        {
            LogWindow.Error($"USB static IP configuration failed: result={result}");
            _usbNetworkingConfigurationInProgress = false;
            // Pico 4U typically lacks USB-share permission → adb Prefer USB.
            EnableAdbUsbMode("SetUsbTetheringStaticIP result=" + result);
            yield break;
        }
        if (result != 0)
        {
            Debug.LogWarning(
                $"USB static IP setter returned {result}, but the configured addresses already match.");
        }

        // SDK 3.4.0: EnableUsbTetheringStaticIP removed; use official switch enum 104.
        PXR_Enterprise.SwitchSystemFunction(
            SystemFunctionSwitchEnum.SFS_USB_TETHERING_STATIC_IP_ENABLED, SwitchEnum.S_ON);
        bool interfaceReady = !addressesChanged && HasLocalIPv4Address(UsbTetheringLocalAddress);
        if (interfaceReady)
        {
            PXR_Enterprise.SwitchSystemFunction(
                SystemFunctionSwitchEnum.SFS_USB_TETHERING, SwitchEnum.S_ON);
            NoteUsbLocalAddress(true);
            FinishUsbNetworkingConfiguration();
            Debug.Log(
                $"USB tethering already up: local={UsbTetheringLocalAddress}, client={UsbTetheringClientAddress}");
            yield break;
        }

        if (addressesChanged)
        {
            PXR_Enterprise.SwitchSystemFunction(
                SystemFunctionSwitchEnum.SFS_USB_TETHERING, SwitchEnum.S_OFF);
            yield return new WaitForSecondsRealtime(1.0f);
        }

        PXR_Enterprise.SwitchSystemFunction(
            SystemFunctionSwitchEnum.SFS_USB_TETHERING, SwitchEnum.S_ON);
        NoteUsbLocalAddress(false);
        FinishUsbNetworkingConfiguration();
        Debug.Log($"USB tethering configured: local={UsbTetheringLocalAddress}, client={UsbTetheringClientAddress}");
    }

    private void FinishUsbNetworkingConfiguration()
    {
        _usbLinkMode = UsbLinkMode.EnterpriseTether;
        if (NetshareTog != null)
        {
            NetshareTog.SetIsOnWithoutNotify(true);
        }

        _usbAddressMisses = 0;
        _usbTetherRecoveryCount = 0;
        _nextAutoConnectTime = 0.0f;
        _nextUsbTetheringStatusTime =
            Time.realtimeSinceStartup + UsbTetheringStatusIntervalSeconds;
        _usbNetworkingConfigurationInProgress = false;
        LogWindow.Info(
            "USB tether ready: headset " + UsbTetheringLocalAddress +
            " → PC " + UsbTetheringClientAddress);
    }

    private void EnsureUsbTetheringEnabled()
    {
        if (_usbLinkMode != UsbLinkMode.EnterpriseTether ||
            !_enterpriseServiceBound ||
            _usbTetheringRecoveryInProgress ||
            Time.realtimeSinceStartup < _nextUsbTetheringStatusTime)
        {
            return;
        }

        _nextUsbTetheringStatusTime =
            Time.realtimeSinceStartup + UsbTetheringStatusIntervalSeconds;
        if (IsUsbLocalAddressPresent())
        {
            _usbAddressMisses = 0;
            return;
        }

        _usbAddressMisses++;
        if (_usbAddressMisses < UsbAddressMissesBeforeRestart)
        {
            Debug.LogWarning(
                $"USB address {UsbTetheringLocalAddress} missing " +
                $"({_usbAddressMisses}/{UsbAddressMissesBeforeRestart}).");
            return;
        }

        _usbAddressMisses = 0;
        StartCoroutine(RestartUsbTetheringForRecovery());
    }

    private IEnumerator RestartUsbTetheringForRecovery()
    {
        _usbTetheringRecoveryInProgress = true;
        _usbTetherRecoveryCount++;
        Debug.LogWarning(
            $"USB address {UsbTetheringLocalAddress} is missing; restarting USB tethering " +
            $"({_usbTetherRecoveryCount}/{UsbTetherRecoveriesBeforeAdbFallback}).");

        if (_usbTetherRecoveryCount > UsbTetherRecoveriesBeforeAdbFallback)
        {
            _usbTetheringRecoveryInProgress = false;
            EnableAdbUsbMode(
                "USB tether address " + UsbTetheringLocalAddress + " never appeared");
            yield break;
        }

        PXR_Enterprise.SwitchSystemFunction(
            SystemFunctionSwitchEnum.SFS_USB_TETHERING_STATIC_IP_ENABLED, SwitchEnum.S_ON);
        PXR_Enterprise.SwitchSystemFunction(
            SystemFunctionSwitchEnum.SFS_USB_TETHERING, SwitchEnum.S_OFF);
        yield return new WaitForSecondsRealtime(0.5f);
        PXR_Enterprise.SwitchSystemFunction(
            SystemFunctionSwitchEnum.SFS_USB_TETHERING, SwitchEnum.S_ON);
        yield return new WaitForSecondsRealtime(1.0f);
        NoteUsbLocalAddress(false);
        _nextLocalAddressProbeTime = 0.0f;
        _usbTetheringRecoveryInProgress = false;
    }

    private static bool HasLocalIPv4Address(string expectedAddress)
    {
        foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (UnicastIPAddressInformation addressInfo in
                     networkInterface.GetIPProperties().UnicastAddresses)
            {
                IPAddress address = addressInfo.Address;
                if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    address.ToString() == expectedAddress)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsUsbLocalAddressPresent()
    {
        if (Time.realtimeSinceStartup < _nextLocalAddressProbeTime)
        {
            return _usbLocalAddressPresent;
        }

        _usbLocalAddressPresent = HasLocalIPv4Address(UsbTetheringLocalAddress);
        _nextLocalAddressProbeTime = Time.realtimeSinceStartup + LocalAddressProbeSeconds;
        return _usbLocalAddressPresent;
    }

    private void NoteUsbLocalAddress(bool present)
    {
        _usbLocalAddressPresent = present;
        _nextLocalAddressProbeTime = Time.realtimeSinceStartup + LocalAddressProbeSeconds;
    }

    private void EnsureUsbTcpConnected()
    {
        if (TcpHandler == null)
        {
            return;
        }

        if (_usbLinkMode == UsbLinkMode.AdbReverse)
        {
            EnsureAdbUsbTcpConnected();
            return;
        }

        if (_usbLinkMode != UsbLinkMode.EnterpriseTether ||
            !_enterpriseServiceBound ||
            _usbNetworkingConfigurationInProgress ||
            _usbTetheringRecoveryInProgress)
        {
            return;
        }

        if (!IsUsbLocalAddressPresent())
        {
            return;
        }

        if (TcpHandler.State == SocketState.CONNECTING)
        {
            return;
        }

        bool configuredForUsb = TcpHandler.GetTargetIP == UsbTetheringClientAddress &&
                                TcpHandler.GetSourceIP == UsbTetheringLocalAddress;
        if (configuredForUsb && TcpHandler.State == SocketState.WORKING)
        {
            return;
        }
        if (Time.realtimeSinceStartup < _nextAutoConnectTime)
        {
            return;
        }

        _nextAutoConnectTime = Time.realtimeSinceStartup + AutoConnectRetrySeconds;
        if (TcpHandler.State == SocketState.WORKING)
        {
            Debug.LogWarning(
                $"Replacing non-USB TCP route: source={TcpHandler.GetSourceIP}, " +
                $"target={TcpHandler.GetTargetIP}");
        }
        Debug.Log($"USB tether auto-connect: {UsbTetheringClientAddress}:{Robot.TcpHandler.TCP_PORT}");
        TcpConnect(UsbTetheringClientAddress);
    }

    /// <summary>
    /// Adb Prefer USB: auto-connect loopback unless a working non-loopback LAN IP is in use.
    /// </summary>
    private void EnsureAdbUsbTcpConnected()
    {
        if (!PreferUsbEnabled)
        {
            return;
        }

        if (TcpHandler.State == SocketState.CONNECTING)
        {
            return;
        }

        // Working LAN (or any non-loopback) wins until user hits Connect / toggles USB.
        if (TcpHandler.State == SocketState.WORKING &&
            !UsbAdbTeleop.IsLoopback(TcpHandler.GetTargetIP))
        {
            return;
        }

        if (TcpHandler.State == SocketState.WORKING &&
            UsbAdbTeleop.IsLoopback(TcpHandler.GetTargetIP))
        {
            return;
        }

        if (Time.realtimeSinceStartup < _nextAutoConnectTime)
        {
            return;
        }

        _nextAutoConnectTime = Time.realtimeSinceStartup + AutoConnectRetrySeconds;
        Debug.Log(
            "USB adb auto-connect: " + UsbAdbTeleop.LoopbackAddress + ":" +
            Robot.TcpHandler.TCP_PORT);
        TcpConnect(UsbAdbTeleop.LoopbackAddress);
    }

    private void SetDeviceSN(string sn)
    {
        TcpHandler.SetDeviceSn(sn);
        Debug.Log("SN: " + sn);
        SN.text = "SN: " + sn;
    }

    private void OnNetShareTog(bool ison)
    {
        if (_usbLinkMode == UsbLinkMode.AdbReverse)
        {
            Debug.Log("OnNetShareTog (Prefer USB / adb):" + ison);
            PlayerPrefs.SetInt(PreferUsbPrefsKey, ison ? 1 : 0);
            PlayerPrefs.Save();
            if (ison)
            {
                LogWindow.Info(
                    "Prefer USB on: pose " + UsbAdbTeleop.LoopbackAddress + ":" +
                    UsbAdbTeleop.PosePort + ", camera cmd :" + UsbAdbTeleop.CameraCommandPort +
                    " + video forward :" + UsbAdbTeleop.CameraVideoPort +
                    " (PC-side adb reverse/forward).");
                _nextAutoConnectTime = 0f;
            }
            else
            {
                LogWindow.Info(
                    "Prefer USB off: use Enter IP with the PC LAN address.");
            }

            return;
        }

        Debug.Log("OnNetShareTog (USB tether):" + ison);
        if (ison)
            PXR_Enterprise.SwitchSystemFunction(SystemFunctionSwitchEnum.SFS_USB_TETHERING, SwitchEnum.S_ON);
        else
            PXR_Enterprise.SwitchSystemFunction(SystemFunctionSwitchEnum.SFS_USB_TETHERING, SwitchEnum.S_OFF);

        PXR_Enterprise.GetSwitchSystemFunctionStatus(SystemFunctionSwitchEnum.SFS_USB_TETHERING,
            (value) => { Debug.Log("SFS_USB_TETHERING:" + value); });
    }

    public void OnQuit()
    {
        Application.Quit();
    }

    public void OnExtraDevBtn()
    {
        ExtDevPanel.SetActive(true);
    }

    public void OnWriteIpBtn()
    {
        IpInputDialog.SetActive(true);
    }

    private void ApplyTrackingPanelState()
    {
        if (HeadTog != null)
        {
            OnHeadTog(HeadTog.isOn);
        }

        if (ControllerTog != null)
        {
            OnControllerTog(ControllerTog.isOn);
        }

        if (HandTrackingTog != null)
        {
            OnHandTrackingTog(HandTrackingTog.isOn);
        }

        if (SendTog != null)
        {
            OnSendTog(SendTog.isOn);
        }

        if (bodyModeDrop != null)
        {
            OnBodyModeDrop(bodyModeDrop.value);
        }
    }

    private void OnBodyModeDrop(int index)
    {
        TrackingData.TrackingType tType = (TrackingData.TrackingType)bodyModeDrop.value;
        int res = 0;
        bool support = true;

        if (tType == TrackingData.TrackingType.Body)
        {
            support = false;
            res = PXR_MotionTracking.GetBodyTrackingSupported(ref support);
        }
        else if (tType == TrackingData.TrackingType.Motion)
        {
            res = PXR_MotionTracking.CheckMotionTrackerNumber(MotionTrackerNum.ONE);
        }

        if (!support || res != 0)
        {
            bodyModeDrop.SetValueWithoutNotify(0);
            HighAccuracy.gameObject.SetActive(false);
            UpdateBodyTracking();
            BodyInfo.text = "Tracker exception, please connect to calibrate tracker!";
            BodyInfo.color = Color.red;
            return;
        }

        HighAccuracy.gameObject.SetActive(index > 0);

        BodyInfo.color = Color.white;
        BodyInfo.text = "Tracker detection is normal!";

        UpdateBodyTracking();
    }


    public void OnOpenCameraOperate()
    {
        if (CameraObj != null)
        {
            if (Permission.HasUserAuthorizedPermission(Permission.Camera) &&
                Permission.HasUserAuthorizedPermission(Permission.Microphone))
            {
                CameraObj.SetActive(!CameraObj.activeSelf);
            }
            else if (!CameraObj.activeSelf)
            {
                var permissionCallbacks = new PermissionCallbacks();
                permissionCallbacks.PermissionGranted += PermissionGranted;
                permissionCallbacks.PermissionDenied += PermissionDenied;

                string[] permissions = { Permission.Camera, Permission.Microphone };
                Permission.RequestUserPermissions(permissions, permissionCallbacks);
            }

            if (!Permission.HasUserAuthorizedPermission(Permission.ExternalStorageRead))
            {
                Permission.RequestUserPermission(Permission.ExternalStorageRead);
            }

            if (!Permission.HasUserAuthorizedPermission(Permission.ExternalStorageWrite))
            {
                Permission.RequestUserPermission(Permission.ExternalStorageWrite);
            }
        }
    }

    private void PermissionDenied(string obj)
    {
        Toast.Show("Permission denied!");
    }

    private void PermissionGranted(string obj)
    {
        if (CameraObj != null)
        {
            CameraObj.SetActive(true);
        }
    }

    private void RefreshLocalIP()
    {
        string localIP = Utils.GetLocalIPv4();
        LocalIP.text = localIP;
    }

    // Obtain the local IPv6 address
    private string GetLocalIPv6()
    {
        string localIP = "Not found";
        foreach (IPAddress ip in Dns.GetHostAddresses(Dns.GetHostName()))
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                localIP = ip.ToString();
                break;
            }
        }

        return localIP;
    }


    private void OnHeadTog(bool on)
    {
        TrackingData.SetHeadOn(on);
        TrackingConfigLock.NotifyPanelChange("head→" + on.ToString().ToLowerInvariant(), true);
        LogWindow.Info($"Tracking Head toggled: {on}");
    }

    private void OnControllerTog(bool on)
    {
        TrackingData.SetControllerOn(on);
        TrackingConfigLock.NotifyPanelChange("controller→" + on.ToString().ToLowerInvariant(), true);
        LogWindow.Info($"Tracking Controller toggled: {on}");
    }

    private void OnHandTrackingTog(bool on)
    {
        TrackingData.SetHandTrackingOn(on);
        TrackingConfigLock.NotifyPanelChange("hand→" + on.ToString().ToLowerInvariant(), true);
    }

    private void OnSendTog(bool on)
    {
        TcpHandler.SendTrackingData = on;
        TrackingConfigLock.NotifyPanelChange("send→" + on.ToString().ToLowerInvariant(), true);
        // Reset FPS
        if (!on)
        {
            FPSDisplay.Reset();
        }
    }

    private void OnHighAccuracy(bool on)
    {
        UpdateBodyTracking();
    }

    private void UpdateBodyTracking()
    {
        TrackingData.TrackingType tType = (TrackingData.TrackingType)bodyModeDrop.value;
        HighAccuracy.gameObject.SetActive(bodyModeDrop.value > 0);
        Debug.Log("UpdateBodyTracking " + tType);
        TrackNum.text = "";
        // Set bone length
        BodyTrackingBoneLength boneLength = new BodyTrackingBoneLength();
        if (bodyModeDrop.value <= 0)
        {
            int ret = PXR_MotionTracking.StopBodyTracking();
            BodyInfo.text = "BodyTracking close";
        }
        else
        {
            int trackerSum = MotionTrackerConnectionCache.Count;
            TrackNum.text = "Num: " + trackerSum;

            if (tType == TrackingData.TrackingType.Body)
            {
                int ret = PXR_MotionTracking.StartBodyTracking(
                    BodyJointSet.BODY_JOINT_SET_BODY_FULL_START, boneLength);
                bool isTracking = false;
                BodyTrackingStatus bodyStatus = new BodyTrackingStatus();
                PXR_MotionTracking.GetBodyTrackingState(ref isTracking, ref bodyStatus);
                if (bodyStatus.stateCode != BodyTrackingStatusCode.BT_VALID &&
                    (bodyStatus.message == BodyTrackingMessage.BT_MESSAGE_TRACKER_NOT_CALIBRATED ||
                     bodyStatus.message == BodyTrackingMessage.BT_MESSAGE_UNKNOWN))
                {
                    PXR_MotionTracking.StartMotionTrackerCalibApp();
                }

                BodyInfo.text = "Start BodyTracking " + ret;
                Debug.Log(" UpdateBodyTracking :" + ret + " trackerSum:" + trackerSum +
                          " state=" + bodyStatus.stateCode + " message=" + bodyStatus.message);
            }
            else if (tType == TrackingData.TrackingType.Motion)
            {
                BodyInfo.text = "Start MotionTracking";
            }
        }

        TrackingData.SetTrackingType(tType);
        string trackerName = tType == TrackingData.TrackingType.Body
            ? "full_body"
            : tType == TrackingData.TrackingType.Motion
                ? "motion_tracker"
                : "none";
        TrackingConfigLock.NotifyPanelChange("tracker→" + trackerName, true);
    }

    private float _lastTime = 0;

    // Update is called once per frame
    void Update()
    {
        EnsureUsbTetheringEnabled();
        EnsureUsbTcpConnected();

        if (TcpHandler.State != SocketState.WORKING)
        {
            if (Time.time - _lastTime > 2)
            {
                _lastTime = Time.time;
                RefreshLocalIP();
            }
        }

        if (AcontrolerTog != null && AcontrolerTog.isOn)
        {
            if (SendDataAction.action != null && SendDataAction.action.WasReleasedThisFrame())
            {
                SendTog.isOn = !SendTog.isOn;
                LogWindow.Info("Sending data: " + SendTog.isOn);
            }
        }
    }

    public void OnQuitBtn()
    {
        Application.Quit();
    }
}
