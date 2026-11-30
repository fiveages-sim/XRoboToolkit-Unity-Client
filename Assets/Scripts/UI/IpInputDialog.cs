using System.Net;
using Robot;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class IpInputDialog : MonoBehaviour
{
    public TMP_InputField TmpInput;
    public TextMeshProUGUI Remind;
    public Button ConnectBtn;
    public Button CloseBtn;
    public TcpHandler TcpHandler;

    public UIOperate uiRobot;

    private bool _connecting = false;

    private void Awake()
    {
        ConnectBtn.onClick.AddListener(OnConnectBtn);
        CloseBtn.onClick.AddListener(OnCloseBtn);
    }

    private void OnEnable()
    {
        Remind.text = "";
        ConnectBtn.gameObject.SetActive(true);
        _connecting = false;
        if (TmpInput != null)
        {
            if (string.IsNullOrWhiteSpace(TmpInput.text) &&
                uiRobot != null &&
                uiRobot.PreferUsbEnabled)
            {
                TmpInput.SetTextWithoutNotify(UsbAdbTeleop.LoopbackAddress);
            }

            TmpInput.shouldHideMobileInput = false;
            TmpInput.Select();
            TmpInput.ActivateInputField();
        }
    }

    private void OnCloseBtn()
    {
        gameObject.SetActive(false);
    }

    public void OnConnectBtn()
    {
        string ip = TmpInput.text;
        if (!IPAddress.TryParse(ip, out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            SetRemind(LogType.Error, "The IP format is incorrect!");
            return;
        }

        bool adbWired = IPAddress.IsLoopback(parsed);
        if (adbWired)
        {
            LogWindow.Warn(
                "Connecting via 127.0.0.1 (ADB reverse). " +
                "Requires: adb reverse tcp:" + UsbAdbTeleop.PosePort +
                " tcp:" + UsbAdbTeleop.PosePort);
        }

        SetRemind(LogType.Log, adbWired ? "Connecting (ADB wired)..." : "Connecting...");
        _connecting = true;
        ConnectBtn.gameObject.SetActive(false);

        // Keep main panel PC Service / Reconnect UI in sync (incl. USB label).
        if (uiRobot != null)
        {
            uiRobot.TcpConnect(ip);
        }
        else
        {
            TcpHandler.Connect(ip);
        }
    }

    private void Update()
    {
        if (TcpHandler != null && _connecting)
        {
            if (TcpHandler.State == SocketState.WORKING)
            {
                if (uiRobot != null)
                {
                    uiRobot.ConnectSuccess();
                }

                gameObject.SetActive(false);
            }
            else if (TcpHandler.State == SocketState.CONNECT_ERROR || TcpHandler.State == SocketState.CLOSE)
            {
                if (!string.IsNullOrEmpty(TcpHandler.ConnectErrorInfo))
                {
                    SetRemind(LogType.Error, TcpHandler.ConnectErrorInfo);
                }
                else
                {
                    SetRemind(LogType.Error, "Connect fail!");
                }

                ConnectBtn.gameObject.SetActive(true);
                _connecting = false;
            }
        }
    }

    public void SetRemind(LogType type, string content)
    {
        if (type == LogType.Error)
        {
            Remind.color = Color.red;
        }
        else
        {
            Remind.color = Color.white;
        }

        Remind.text = content;
    }
}
