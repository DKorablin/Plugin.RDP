using System;
using System.Drawing;
using System.Windows.Forms;
using MSTSCLib;
using Plugin.RDP.Bll;
using Plugin.RDP.Properties;
using Plugin.RDP.RDP;
using Plugin.RDP.RemoteCommand;
using SAL.Flatbed;
using SAL.Windows;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Plugin.RDP
{
	internal partial class DocumentRdpClient : UserControl, IPluginSettings<DocumentRdpClientSettings>
	{
		private DocumentRdpClientSettings _settings;
		private Boolean _isControlCreated = false;
		private FormWindowState _lastWindowState;
		/// <summary>User logged in and display control channel is available</summary>
		private Boolean _isLoggedIn = false;
		/// <summary>Remote size was changed by full screen mode and must be restored even if client area is unchanged</summary>
		private Boolean _isResizeForced = false;
		/// <summary>Resize mode captured on connect and updated when plugin settings are changed</summary>
		private RdpClient.SessionResizeMode _resizeMode = RdpClient.SessionResizeMode.Auto;
		/// <summary>Remote session resize is delayed till user stops resizing the window</summary>
		private readonly Timer _resizeTimer = new Timer() { Interval = 500, };
		/// <summary>Settings that are applied only on connect were changed while the session is connected</summary>
		private Boolean _isReconnectRequired = false;
		/// <summary>The session is disconnected by user request to reconnect with the new settings</summary>
		private Boolean _isReconnectPending = false;
		/// <summary>Reconnect prompt is delayed till user stops changing the settings</summary>
		private readonly Timer _reconnectPromptTimer = new Timer() { Interval = 1500, };
		/// <summary>Fills Windows Security dialog when server policy requires to enter the password manually</summary>
		private CredentialPromptAutoFill _credentialPromptAutoFill;
		/// <summary>Sends commands to the remote session over the virtual channel. Null if the channel is not registered</summary>
		private RemoteCommandClient _remoteCommandClient;

		Object IPluginSettings.Settings => this.Settings;

		public DocumentRdpClientSettings Settings
		{
			get
			{
				if(this._settings == null)
				{
					this._settings = new DocumentRdpClientSettings();
					this._settings.PropertyChanged += new System.ComponentModel.PropertyChangedEventHandler(this.Settings_PropertyChanged);
				}
				return this._settings;
			}
		}

		SettingsDataSet.TreeRow _treeRow;
		private SettingsDataSet.TreeRow TreeRow
			=> this._treeRow == null && this.Settings.TreeId != null
				? this._treeRow = this.Plugin.Settings.XmlSettings.GetTreeNode(this.Settings.TreeId.Value)
				: this._treeRow;

		SettingsDataSet.RdpClientRow _rdpClientRow;
		private SettingsDataSet.RdpClientRow RdpClientRow
			=> this._rdpClientRow ?? (this._rdpClientRow = this.Plugin.Settings.XmlSettings.GetClientRow(this.TreeRow.TreeID));

		/// <summary>Remote session follows the client area (or the screen in full screen mode). Explicitly specified desktop size is never changed</summary>
		private Boolean IsSessionResizable
			=> this.RdpClientRow.DesktopSizeI.SameAsClient || this.RdpClientRow.DesktopSizeI.FullScreen;

		private RdpClient _rdpClient;
		private RdpClient RdpClient
		{
			get
			{
				if(this._rdpClient == null)
				{
					RdpClient.Initialize(this.Plugin, this);
					this._rdpClient = RdpClient.AllocClient(this.Plugin, this);

					this._rdpClient.OnConnected += new EventHandler(this.RdpClient_OnConnected);
					this._rdpClient.OnLoginComplete += new EventHandler(this.RdpClient_OnLoginComplete);
					this._rdpClient.OnDisconnected += new AxMSTSCLib.IMsTscAxEvents_OnDisconnectedEventHandler(this.RdpClient_OnDisconnected);
					this._rdpClient.OnRequestLeaveFullScreen += new EventHandler(this.RdpClient_OnRequestLeaveFullScreen);
					this._rdpClient.OnEnterFullScreenMode += new EventHandler(this.RdpClient_OnEnterFullScreenMode);
					this._rdpClient.OnLeaveFullScreenMode += new EventHandler(this.RdpClient_OnLeaveFullScreenMode);

					this._rdpClient.AdvancedSettings2.ContainerHandledFullScreen = 0;//The client automatically opens in full screen.
					this._rdpClient.AdvancedSettings2.SmartSizing = false;
					this.CreateRemoteCommandChannel();

					this._rdpClient.Control.Size = this.Size;
					this._rdpClient.Control.Show();
				}
				return this._rdpClient;
			}
		}

		/// <summary>Remote command server is running in the connected session</summary>
		public Boolean IsRemoteCommandAvailable
			=> this._remoteCommandClient?.IsServerReady == true;

		private PluginWindows Plugin => (PluginWindows)this.Window.Plugin.Instance;
		private IWindow Window => (IWindow)base.Parent;

		public DocumentRdpClient()
		{
			this.InitializeComponent();
			this._resizeTimer.Tick += new EventHandler(this.ResizeTimer_Tick);
			this._reconnectPromptTimer.Tick += new EventHandler(this.ReconnectPromptTimer_Tick);
		}

		protected override void OnCreateControl()
		{
			if(_isControlCreated)
				return;

			if(this.Settings.TreeId == null)
			{
				this.Window.Close();
				return;
			}
			this.UpdateCaption();
			this.Window.SetDockAreas(DockAreas.Document | DockAreas.Float);

			this.Window.Shown += new EventHandler(this.Window_Shown);
			this.Window.Closed += new EventHandler(this.Window_Closed);
			_lastWindowState = this.ParentForm?.WindowState ?? FormWindowState.Normal;//Exception if ParentForm is null
			if(this.ParentForm != null)
				this.ParentForm.ClientSizeChanged += this.ParentForm_ClientSizeChanged;

			this.Plugin.Settings.XmlSettings.RdpClientStateChange += new EventHandler<RdpStateEventArgs>(this.XmlSettings_RdpClientConnected);
			this.TreeRow.PropertyChanged += new PropertyChangedEventHandler(this.TreeRow_PropertyChanged);
			this.RdpClientRow.PropertyChanged += new PropertyChangedEventHandler(this.RdpClientRow_PropertyChanged);
			this.Plugin.Settings.PropertyChanged += new PropertyChangedEventHandler(this.PluginSettings_PropertyChanged);
			base.OnCreateControl();
			_isControlCreated = true;
			this.SetConnectingState(false);
		}

		/// <summary>Executes the PowerShell script in the remote session and returns its output</summary>
		/// <exception cref="InvalidOperationException">The channel is not registered for this session window or the remote command server is not running in the session</exception>
		/// <exception cref="RemoteCommandException">The command is not executed or is interrupted</exception>
		public Task<RemoteCommandResult> ExecuteRemoteCommandAsync(String script, System.Threading.CancellationToken cancellationToken = default)
		{
			if(String.IsNullOrEmpty(script))
				throw new ArgumentNullException(nameof(script));
			if(this._remoteCommandClient == null)
				throw new InvalidOperationException($"Remote command channel is not registered for {this.TreeRow.Name}. Turn on \"Remote commands → Client enabled\" and reopen the session window");

			return this._remoteCommandClient.ExecuteAsync(script, cancellationToken);
		}

		/// <summary>Registers the remote command virtual channel. Channels can be registered only once and only before connection</summary>
		private void CreateRemoteCommandChannel()
		{
			PluginSettings settings = this.Plugin.Settings;
			if(!settings.RemoteCommandClientEnabled)
				return;

			String channelName = settings.RemoteCommandChannelName;
			try
			{
				this._rdpClient.MsRdpClient.CreateVirtualChannels(channelName);
			} catch(COMException exc)
			{
				this.Plugin.Trace.TraceEvent(TraceEventType.Warning, 1, "Remote command channel {0} can't be registered: {1}", channelName, exc.Message);
				return;
			}

			this._remoteCommandClient = new RemoteCommandClient(this, this._rdpClient, channelName, this.Plugin.Trace);
			this._rdpClient.OnChannelReceivedData += new AxMSTSCLib.IMsTscAxEvents_OnChannelReceivedDataEventHandler(this.RdpClient_OnChannelReceivedData);
		}

		private void RdpClient_OnChannelReceivedData(Object sender, AxMSTSCLib.IMsTscAxEvents_OnChannelReceivedDataEvent e)
			=> this._remoteCommandClient?.OnDataReceived(e.chanName, e.data);

		private void ParentForm_ClientSizeChanged(Object sender, EventArgs e)
		{
			if(_lastWindowState != this.ParentForm.WindowState)
			{
				switch(_lastWindowState = this.ParentForm.WindowState)
				{
				case FormWindowState.Maximized:
					this.RdpClient.GoFullScreen();
					break;
				case FormWindowState.Normal:
					this.RdpClient.LeaveFullScreen();
					this.FitSessionAfterLeaveFullScreen();
					break;
				}
			}
		}

		protected override void OnResize(EventArgs e)
		{
			base.OnResize(e);
			this.ScheduleResizeSession();
		}

		/// <summary>Restarts resize timer so remote session will be resized after user stops resizing the window</summary>
		private void ScheduleResizeSession()
		{
			if(!this._isLoggedIn || this._rdpClient == null || !this.IsSessionResizable)
				return;

			this._resizeTimer.Stop();
			this._resizeTimer.Start();
		}

		private void ResizeTimer_Tick(Object sender, EventArgs e)
		{
			this._resizeTimer.Stop();

			if(!this._isLoggedIn || this._rdpClient == null || !this.IsSessionResizable)
				return;
			if(this.ParentForm?.WindowState == FormWindowState.Minimized || this.ClientSize.Width <= 0 || this.ClientSize.Height <= 0)
				return;

			//In full screen mode remote session is fitted to the screen where the control is shown
			Boolean isFullScreen = this.RdpClient.MsRdpClient.FullScreen;
			Size size = isFullScreen
				? Screen.FromControl(this).Bounds.Size
				: this.ClientSize;

			Boolean allowReconnect = this.RdpClientRow.ConnectionTypeI != ConnectionType.VirtualMachineConsoleConnect;
			RdpClient.ResizeMethod method = this.RdpClient.ResizeSession(size, this._resizeMode, allowReconnect, this._isResizeForced);
			this._isResizeForced = isFullScreen;//Remote size differs from client area and must be restored after leaving full screen
			if(method != RdpClient.ResizeMethod.None)
				this.Plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "Session {0} resized to {1}x{2} using {3}", this.RdpClientRow.Server, size.Width, size.Height, method);
		}

		/// <summary>Fits remote session into the client area after leaving full screen mode</summary>
		private void FitSessionAfterLeaveFullScreen()
		{
			if(!this.IsSessionResizable)
				this.RdpClient.AdvancedSettings2.SmartSizing = true;//Remote desktop is bigger than client area
			else if(this._resizeMode != RdpClient.SessionResizeMode.None)
			{
				this._isResizeForced = true;
				this.ScheduleResizeSession();
			}
		}

		private void Settings_PropertyChanged(Object sender, System.ComponentModel.PropertyChangedEventArgs e)
		{
			switch(e.PropertyName)
			{
			case nameof(DocumentRdpClientSettings.IsConnected):
				if(this.Settings.IsConnected)
					this.Connect();
				else
					this.Disconnect();
				break;
			}
		}

		/// <summary>Client node is renamed</summary>
		private void TreeRow_PropertyChanged(Object sender, PropertyChangedEventArgs e)
		{
			if(e.PropertyName == nameof(SettingsDataSet.TreeRow.Name))
				this.UpdateCaption();
		}

		/// <summary>Client settings are changed in the editor. Apply them to the open session or ask to reconnect</summary>
		private void RdpClientRow_PropertyChanged(Object sender, PropertyChangedEventArgs e)
		{
			switch(e.PropertyName)
			{
			case nameof(SettingsDataSet.RdpClientRow.IconIdI):
				this.UpdateTabIcon();
				break;
			case nameof(SettingsDataSet.RdpClientRow.DesktopSizeI):
				this.ApplyDesktopSize();
				break;
			default://All other settings are negotiated with the server only on connect
				this.RequestReconnect();
				break;
			}
		}

		/// <summary>Plugin settings are changed. Apply them to the open session</summary>
		private void PluginSettings_PropertyChanged(Object sender, PropertyChangedEventArgs e)
		{
			PluginSettings settings = this.Plugin.Settings;
			switch(e.PropertyName)
			{
			case nameof(PluginSettings.ResizeMode):
				this._resizeMode = settings.ResizeMode;
				if(!this._isLoggedIn || this._rdpClient == null || !this.IsSessionResizable)
					break;

				if(this._resizeMode != RdpClient.SessionResizeMode.SmartSizing)
					this.RdpClient.AdvancedSettings2.SmartSizing = false;
				this._isResizeForced = true;
				this.ScheduleResizeSession();
				break;
			case nameof(PluginSettings.AltTab):
			case nameof(PluginSettings.AltShiftTab):
			case nameof(PluginSettings.AltEsc):
			case nameof(PluginSettings.AltSpace):
			case nameof(PluginSettings.CtrlEsc):
			case nameof(PluginSettings.CtrlAltDel):
			case nameof(PluginSettings.FullScreen):
				if(this._rdpClient == null || this.RdpClient.ConnectionStatus == RdpClient.ConnectionState.Disconnected)
					break;

				try
				{
					this.ApplyHotKeys(settings);
				} catch(COMException exc)
				{
					this.Plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "Hot keys can't be changed in the open session {0}: {1}", this.RdpClientRow.Server, exc.Message);
					this.RequestReconnect();
				}
				break;
			}
		}

		/// <summary>Fit the open session to the changed desktop size settings</summary>
		private void ApplyDesktopSize()
		{
			if(!this._isLoggedIn || this._rdpClient == null)
				return;//Desktop size will be applied on connect

			DesktopSizeParser desktopSize = this.RdpClientRow.DesktopSizeI;
			Boolean isFullScreen = this.RdpClient.MsRdpClient.FullScreen;
			if(desktopSize.FullScreen)
			{
				if(!isFullScreen)
					this.RdpClient.GoFullScreen();//Session is fitted to the screen in OnEnterFullScreenMode
			} else if(desktopSize.SameAsClient)
			{
				if(isFullScreen)
					this.RdpClient.LeaveFullScreen();//Session is fitted to the client area in OnLeaveFullScreenMode
				else
				{
					this.RdpClient.AdvancedSettings2.SmartSizing = false;
					this._isResizeForced = true;
					this.ScheduleResizeSession();
				}
			} else if(!desktopSize.Size.IsEmpty)
			{
				this._resizeTimer.Stop();
				if(isFullScreen)
					this.RdpClient.LeaveFullScreen();

				Boolean allowReconnect = this.RdpClientRow.ConnectionTypeI != ConnectionType.VirtualMachineConsoleConnect;
				RdpClient.ResizeMethod method = this.RdpClient.ResizeSession(desktopSize.Size, this._resizeMode, allowReconnect, true);
				this._isResizeForced = false;
				if(method == RdpClient.ResizeMethod.None || method == RdpClient.ResizeMethod.SmartSizing)
					this.RequestReconnect();//Remote resolution is not changed
				else
					this.Plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "Session {0} resized to {1}x{2} using {3}", this.RdpClientRow.Server, desktopSize.Size.Width, desktopSize.Size.Height, method);
				this.RdpClient.AdvancedSettings2.SmartSizing = true;//Remote desktop can be bigger than client area
			}
		}

		/// <summary>Mark the session as using outdated settings and ask the user to reconnect after he stops changing the settings</summary>
		private void RequestReconnect()
		{
			if(this._rdpClient == null || this.RdpClient.ConnectionStatus == RdpClient.ConnectionState.Disconnected)
				return;//New settings will be applied on connect

			if(!this._isReconnectRequired)
			{
				this._isReconnectRequired = true;
				this.UpdateCaption();
			}
			this._reconnectPromptTimer.Stop();
			this._reconnectPromptTimer.Start();
		}

		private void ReconnectPromptTimer_Tick(Object sender, EventArgs e)
		{
			this._reconnectPromptTimer.Stop();
			if(!this._isReconnectRequired || this._rdpClient == null || this.RdpClient.ConnectionStatus == RdpClient.ConnectionState.Disconnected)
				return;

			String message = $"Settings of {this.TreeRow.Name} were changed. Some of them are applied only on connect.{Environment.NewLine}Reconnect now?";
			if(MessageBox.Show(message, this.Window.Caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes
				&& this.RdpClient.ConnectionStatus != RdpClient.ConnectionState.Disconnected)
			{
				this._isReconnectPending = true;
				this.RdpClient.MsRdpClient.Disconnect();//User already confirmed, so RequestClose confirmation is not needed
			}
		}

		/// <summary>Show the client name and whether the session must be reconnected to apply changed settings</summary>
		private void UpdateCaption()
			=> this.Window.Caption = this._isReconnectRequired
				? $"{this.TreeRow.Name} (reconnect required)"
				: this.TreeRow.Name;

		private void Window_Shown(Object sender, EventArgs e)
			=> this.Connect();

		private void Window_Closed(Object sender, EventArgs e)
		{
			this.Plugin.Settings.XmlSettings.RdpClientStateChange -= new EventHandler<RdpStateEventArgs>(this.XmlSettings_RdpClientConnected);
			this.TreeRow.PropertyChanged -= new PropertyChangedEventHandler(this.TreeRow_PropertyChanged);
			this.RdpClientRow.PropertyChanged -= new PropertyChangedEventHandler(this.RdpClientRow_PropertyChanged);
			this.Plugin.Settings.PropertyChanged -= new PropertyChangedEventHandler(this.PluginSettings_PropertyChanged);

			this._isLoggedIn = false;
			this._isReconnectPending = false;
			this._resizeTimer.Stop();
			this._resizeTimer.Dispose();
			this._reconnectPromptTimer.Stop();
			this._reconnectPromptTimer.Dispose();
			this._credentialPromptAutoFill?.Dispose();
			this._credentialPromptAutoFill = null;

			this.RdpClient.OnConnected -= new EventHandler(this.RdpClient_OnConnected);
			this.RdpClient.OnLoginComplete -= new EventHandler(this.RdpClient_OnLoginComplete);
			this.RdpClient.OnDisconnected -= new AxMSTSCLib.IMsTscAxEvents_OnDisconnectedEventHandler(this.RdpClient_OnDisconnected);
			this.RdpClient.OnRequestLeaveFullScreen -= new EventHandler(this.RdpClient_OnRequestLeaveFullScreen);
			this.RdpClient.OnEnterFullScreenMode -= new EventHandler(this.RdpClient_OnEnterFullScreenMode);
			this.RdpClient.OnLeaveFullScreenMode -= new EventHandler(this.RdpClient_OnLeaveFullScreenMode);
			if(this._remoteCommandClient != null)
			{
				this.RdpClient.OnChannelReceivedData -= new AxMSTSCLib.IMsTscAxEvents_OnChannelReceivedDataEventHandler(this.RdpClient_OnChannelReceivedData);
				this._remoteCommandClient.OnDisconnected();
			}

			if(this.RdpClient.ConnectionStatus == RdpClient.ConnectionState.Connected)
			{
				this.Disconnect();
				this.Plugin.Settings.XmlSettings.OnClientChangeState(this.Settings.TreeId.Value, RdpStateEventArgs.StateType.Disconnect);
			}
		}

		private void XmlSettings_RdpClientConnected(Object sender, RdpStateEventArgs e)
		{
			if(e.TreeId == this.Settings.TreeId)
			{
				switch(e.State){
				case RdpStateEventArgs.StateType.Connect:
					if(this.RdpClient.ConnectionStatus == RdpClient.ConnectionState.Disconnected)
						this.Connect();
					break;
				case RdpStateEventArgs.StateType.Disconnect:
					this.Disconnect();
					break;
				case RdpStateEventArgs.StateType.Focus:
					base.Focus();
					break;
				}
			}
		}

		private void Disconnect()
		{
			if(this.RdpClient.ConnectionStatus == RdpClient.ConnectionState.Connected)
			{//TODO: Test on older versions of RDP. Perhaps we need to switch completely to RequestClose.
				if(this.RdpClient.Version.Major < 10)
					this.RdpClient.MsRdpClient.Disconnect();
				else
					this.RdpClient.MsRdpClient.RequestClose();
			}
		}

		private void Connect()
		{
			if(this.RdpClient.ConnectionStatus == RDP.RdpClient.ConnectionState.Connecting || this.RdpClient.ConnectionStatus == RDP.RdpClient.ConnectionState.Connected)
			{//An error appears in SAL.EnvDTE when attempting to reopen the RDPClient window.
				this.Plugin.Trace.TraceEvent(TraceEventType.Information, 0, "Attempt to call Connect to {0} Ctrl. Server: {1}", this.RdpClient.ConnectionStatus, this.RdpClientRow.Server);
				return;
			}

			PluginSettings settings = this.Plugin.Settings;
			this._resizeMode = settings.ResizeMode;
			this.RdpClient.MsRdpClient.Server = String.IsNullOrEmpty(this.RdpClientRow.Server)
				? this.TreeRow.Name
				: this.RdpClientRow.Server;//If Server is empty then use TreeRow Name as Server Name

			if(!String.IsNullOrEmpty(this.RdpClientRow.UserName))
				this.RdpClient.MsRdpClient.UserName = this.RdpClientRow.UserName;

			if(!String.IsNullOrEmpty(this.RdpClientRow.PasswordI))
				this.RdpClient.AdvancedSettings2.ClearTextPassword = this.RdpClientRow.GetPassword();

			if(!String.IsNullOrEmpty(this.RdpClientRow.DomainI))
				this.RdpClient.MsRdpClient.Domain = this.RdpClientRow.DomainI;

			IMsRdpClientAdvancedSettings advanced = this.RdpClient.AdvancedSettings2;
			IMsRdpClientAdvancedSettings4 advanced4 = this.RdpClient.AdvancedSettings5;
			IMsRdpClientAdvancedSettings5 advanced5 = this.RdpClient.AdvancedSettings6;
			IMsRdpClientAdvancedSettings6 advanced6 = this.RdpClient.AdvancedSettings7;
			IMsRdpClientAdvancedSettings7 advanced7 = this.RdpClient.AdvancedSettings8;
			IMsRdpClientAdvancedSettings8 advanced8 = this.RdpClient.AdvancedSettings9;

			advanced.RDPPort = this.RdpClientRow.ConnectPortI;

			advanced.PerformanceFlags = (Int32)this.RdpClientRow.PerformanceFlagsI;
			advanced.GrabFocusOnConnect = false;

			advanced.EnableWindowsKey = 1;

			this.ApplyHotKeys(settings);

			advanced.RedirectDrives = (this.RdpClientRow.RedirectI & RedirectFlags.Drives) == RedirectFlags.Drives;
			advanced.RedirectPorts = (this.RdpClientRow.RedirectI & RedirectFlags.Ports) == RedirectFlags.Ports;
			advanced.RedirectPrinters = (this.RdpClientRow.RedirectI & RedirectFlags.Printers) == RedirectFlags.Printers;
			advanced.RedirectSmartCards = (this.RdpClientRow.RedirectI & RedirectFlags.SmartCards) == RedirectFlags.SmartCards;

			advanced.MinutesToIdleTimeout = this.RdpClientRow.MinutesToIdle;

			this.RdpClient.SecuredSettings2.AudioRedirectionMode = (Int32)this.RdpClientRow.RedirectAudioI;
			this.RdpClient.SecuredSettings2.KeyboardHookMode = (Int32)this.RdpClientRow.KeyboardHookI;

			advanced4.AuthenticationLevel = (UInt32)this.RdpClientRow.AuthenticationLevelI;

			if(advanced5 != null)
			{
				advanced5.EnableAutoReconnect = true;
				advanced5.AudioRedirectionMode = (UInt32)this.RdpClientRow.RedirectAudioI;
				advanced5.RedirectClipboard = (this.RdpClientRow.RedirectI & RedirectFlags.Clipboard) == RedirectFlags.Clipboard;
				advanced5.RedirectPOSDevices = (this.RdpClientRow.RedirectI & RedirectFlags.PointOfService) == RedirectFlags.PointOfService;
			}

			if(advanced6 != null)
				advanced6.EnableCredSspSupport = true;

			if(advanced8 != null)
				advanced8.AudioCaptureRedirectionMode = (this.RdpClientRow.RedirectI & RedirectFlags.AudioCapture) == RedirectFlags.AudioCapture;

			if(this.RdpClientRow.ConnectionTypeI == ConnectionType.VirtualMachineConsoleConnect)
			{
				advanced.ConnectToServerConsole = true;
				if(advanced6 != null)
				{
					advanced6.AuthenticationLevel = 0u;
					advanced6.AuthenticationServiceClass = "Microsoft Virtual Console Service";
				}
				if(advanced7 != null)
				{
					advanced7.PCB = this.RdpClientRow.VirtualMachineId;
					advanced7.NegotiateSecurityLayer = false;
				}
			} else
			{
				advanced.ConnectToServerConsole = this.RdpClientRow.ConnectConsole;
				advanced4.EnableAutoReconnect = true;
				advanced4.MaxReconnectAttempts = 20;
				if(advanced6 != null)
					advanced6.ConnectToAdministerServer = this.RdpClientRow.ConnectConsole;

				IMsRdpClientNonScriptable4 nonScriptable = (IMsRdpClientNonScriptable4)this.RdpClient.GetOcx();
				nonScriptable.PromptForCredentials = false;
				nonScriptable.NegotiateSecurityLayer = true;

				if(advanced7 != null)
					advanced7.AudioQualityMode = (UInt32)this.RdpClientRow.RedirectAudioQualityI;

				//Remote application
				if(this.RdpClientRow.RunApplication)
				{
					this.RdpClient.SecuredSettings2.StartProgram = this.RdpClientRow.RunApplicationPathI;
					this.RdpClient.SecuredSettings2.WorkDir = this.RdpClientRow.RunApplicationWorkingDirI;
					advanced.MaximizeShell = this.RdpClientRow.RunApplicationMaximize ? 1 : 0;
				}

				this.RdpClient.MsRdpClient.ColorDepth = this.RdpClientRow.ColorDepthI;

				//Desktop size
				if(this.RdpClientRow.DesktopSizeI.FullScreen)
				{
					Size size = Screen.FromControl(this).Bounds.Size;

					this.RdpClient.SetDesktopSize(size);

					this.RdpClient.GoFullScreen();
				} else if(this.RdpClientRow.DesktopSizeI.SameAsClient)
					this.RdpClient.SetDesktopSize(base.Size);
				else if(!this.RdpClientRow.DesktopSizeI.Size.IsEmpty)
					this.RdpClient.SetDesktopSize(this.RdpClientRow.DesktopSizeI.Size);
				else
					throw new InvalidOperationException("Unknown type of DesktopSize specified");
			}

			//Gateway
			IMsRdpClientTransportSettings transportSettings = this.RdpClient.TransportSettings;
			if(this.RdpClientRow.GatewayEnabled)
			{
				UInt32 gatewayUsageMethod = this.RdpClientRow.GatewayBypass ? 2u : 1u;
				transportSettings.GatewayProfileUsageMethod = 1u;
				transportSettings.GatewayUsageMethod = gatewayUsageMethod;
				UInt32 value = (UInt32)this.RdpClientRow.GatewayLogonMethodI;
				transportSettings.GatewayCredsSource = value;
				transportSettings.GatewayHostname =this.RdpClientRow.GatewayServer;
				IMsRdpClientTransportSettings2 transportSettings2 = this.RdpClient.TransportSettings2;
				if(transportSettings2 != null)
				{
					transportSettings2.GatewayCredSharing = this.RdpClientRow.GatewayShareAuth ? 1u : 0u;
					transportSettings2.GatewayUsername =this.RdpClientRow.GatewayUserName;
					transportSettings2.GatewayDomain = this.RdpClientRow.GatewayDomain;
					transportSettings2.GatewayPassword = this.RdpClientRow.GetGatewayPassword();
				}
			} else
			{
				transportSettings.GatewayProfileUsageMethod = 0u;
				transportSettings.GatewayUsageMethod = 0u;
			}

			this.RdpClient.MsRdpClient.ConnectingText = "Connecting...";
			this.StartCredentialPromptAutoFill();
			this.RdpClient.MsRdpClient.Connect();
		}

		/// <summary>Hot keys (virtual-key code only, modifiers are fixed by the RDP control)</summary>
		private void ApplyHotKeys(PluginSettings settings)
		{
			IMsRdpClientAdvancedSettings advanced = this.RdpClient.AdvancedSettings2;
			if(settings.AltTab != Keys.None)
				advanced.HotKeyAltTab = (Int32)settings.AltTab;
			if(settings.AltShiftTab != Keys.None)
				advanced.HotKeyAltShiftTab = (Int32)settings.AltShiftTab;
			if(settings.AltEsc != Keys.None)
				advanced.HotKeyAltEsc = (Int32)settings.AltEsc;
			if(settings.AltSpace != Keys.None)
				advanced.HotKeyAltSpace = (Int32)settings.AltSpace;
			if(settings.CtrlEsc != Keys.None)
				advanced.HotKeyCtrlEsc = (Int32)settings.CtrlEsc;
			if(settings.CtrlAltDel != Keys.None)
				advanced.HotKeyCtrlAltDel = (Int32)settings.CtrlAltDel;
			if(settings.FullScreen != Keys.None)
				advanced.HotKeyFullScreen = (Int32)settings.FullScreen;
		}

		/// <summary>Starts waiting for the Windows Security dialog if the feature is enabled and the password is stored</summary>
		private void StartCredentialPromptAutoFill()
		{
			this._credentialPromptAutoFill?.Stop();

			if(!this.Plugin.Settings.AutoFillPasswordPrompt || String.IsNullOrEmpty(this.RdpClientRow.PasswordI))
				return;

			if(this._credentialPromptAutoFill == null)
				this._credentialPromptAutoFill = new CredentialPromptAutoFill(this.Plugin.Trace);
			this._credentialPromptAutoFill.Start(this.RdpClientRow.UserName, this.RdpClientRow.GetPassword());
		}

		private void RdpClient_OnConnected(Object sender, EventArgs e)
		{
			this.ClearReconnectRequired();//Session is connected with the current settings
			this.SetConnectingState(true);
			this.Plugin.Settings.XmlSettings.OnClientChangeState(this.Settings.TreeId.Value, RdpStateEventArgs.StateType.Connect);
		}

		private void ClearReconnectRequired()
		{
			this._reconnectPromptTimer.Stop();
			if(this._isReconnectRequired)
			{
				this._isReconnectRequired = false;
				this.UpdateCaption();
			}
		}

		private void RdpClient_OnLoginComplete(Object sender, EventArgs e)
		{
			this._isLoggedIn = true;
			this._credentialPromptAutoFill?.Stop();
			this.ScheduleResizeSession();//Client area could be changed while user was logging in
		}

		System.Threading.Timer _xpHack;
		private void RdpClient_OnDisconnected(Object sender, AxMSTSCLib.IMsTscAxEvents_OnDisconnectedEvent e)
		{
			this._isLoggedIn = false;
			this._isResizeForced = false;
			this._resizeTimer.Stop();
			this._credentialPromptAutoFill?.Stop();
			this._remoteCommandClient?.OnDisconnected();
			this.RdpClient.ResetResizeState();
			this.ClearReconnectRequired();

			this.SetConnectingState(false);
			this.RdpClient.MsRdpClient.ConnectingText = "Disconnected";
			if(e != null)
			{//Event could be called from code
				String disconnectionReason = this.RdpClient.GetErrorDescription((UInt32)e.discReason);
				this.Plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, disconnectionReason);
			}

			this.Plugin.Settings.XmlSettings.OnClientChangeState(this.Settings.TreeId.Value, RdpStateEventArgs.StateType.Disconnect);

			if(this._isReconnectPending)
			{//Disconnected to apply changed settings. Connect is delayed because it can't be called from the disconnect event
				this._isReconnectPending = false;
				base.BeginInvoke((MethodInvoker)delegate
				{
					if(!base.IsDisposed)
						this.Connect();
				});
			} else if(this.Plugin.Settings.CloseWindowAfterDisconnect)
			{
				if(this.RdpClient.Version.Build <= 6001)//An error occurs when attempting to close a window immediately after a disconnect. (This issue doesn't occur in Win7.)
					this._xpHack = new System.Threading.Timer(CloseWindowByTimer, this, 1000, System.Threading.Timeout.Infinite);
				else
					this.Window.Close();
			}
		}

		private void RdpClient_OnRequestLeaveFullScreen(Object sender, EventArgs e)
		{
			this.Plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "RDP requesting to leave full screen for: {0}", this.RdpClientRow.Server);

			// Force control to refresh and resize
			this.RdpClient.Control.Refresh();
			this.RdpClient.Control.Size = this.Size;
			this.RdpClient.Control.Invalidate();

			// Ensure parent form state is tracked correctly
			if(this.ParentForm != null)
				_lastWindowState = this.ParentForm.WindowState;

			this.FitSessionAfterLeaveFullScreen();
		}

		/// <summary>Full screen mode is entered by hot key, connection bar or from code</summary>
		private void RdpClient_OnEnterFullScreenMode(Object sender, EventArgs e)
		{
			this.Plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "RDP entered full screen for: {0}", this.RdpClientRow.Server);
			this.ScheduleResizeSession();//Fit remote session to the screen
		}

		/// <summary>Full screen mode is left by hot key, connection bar or from code</summary>
		private void RdpClient_OnLeaveFullScreenMode(Object sender, EventArgs e)
		{
			if(this.ParentForm != null)
				_lastWindowState = this.ParentForm.WindowState;

			this.FitSessionAfterLeaveFullScreen();
		}

		private static void CloseWindowByTimer(Object pThis)
		{
			DocumentRdpClient document = (DocumentRdpClient)pThis;
			document._xpHack.Dispose();
			document.Window.Close();
		}

		private void SetConnectingState(Boolean isConnected)
		{
			this.Settings.IsConnected = isConnected;
			this.UpdateTabIcon();
		}

		/// <summary>Show the client icon in the connection state</summary>
		private void UpdateTabIcon()
		{
			Boolean isConnected = this.Settings.IsConnected;
			switch(this.RdpClientRow.IconIdI)
			{
			case 0:
				if(isConnected)
					this.Window.SetTabPicture(Resources.iconClientConnected);
				else
					this.Window.SetTabPicture(Resources.iconClientDisconnected);
				break;
			case 1:
				if(isConnected)
					this.Window.SetTabPicture(Resources.iconRDP2Connected);
				else
					this.Window.SetTabPicture(Resources.iconRDP2Disconnected);
				break;
			}
		}
	}
}