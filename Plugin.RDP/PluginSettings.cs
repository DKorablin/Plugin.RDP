using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing.Design;
using System.Windows.Forms;
using System.Windows.Forms.Design;
using Plugin.RDP.Bll;
using Plugin.RDP.RDP;

namespace Plugin.RDP
{
	public class PluginSettings : INotifyPropertyChanged
	{
		private static class Defaults
		{
			public const Boolean IsThumbnail = false;
			public const Boolean UseMultipleMonitors = false;
			public const Boolean CloseWindowAfterDisconnect = true;
			public const RdpClient.SessionResizeMode ResizeMode = RdpClient.SessionResizeMode.Auto;
			public const Boolean AutoFillPasswordPrompt = false;
			public const Boolean EncryptPassword = true;
			//RDP control hot keys accept only virtual-key code. Modifier is fixed: ALT or CTRL+ALT
			public const Keys AltTab = Keys.PageUp;
			public const Keys AltShiftTab = Keys.PageDown;
			public const Keys AltEsc = Keys.Insert;
			public const Keys AltSpace = Keys.Delete;

			public const Keys CtrlEsc = Keys.Home;
			public const Keys CtrlAltDelete = Keys.End;

			public const Keys FullScreen = Keys.Cancel;//CTRL+ALT+BREAK sends VK_CANCEL

			public const Boolean RemoteCommandClientEnabled = true;
			public const Boolean RemoteCommandServerEnabled = false;
			public const String RemoteCommandChannelName = "SALCMD";
			public const String RemoteCommandShell = "powershell.exe";
			public const String RemoteCommandShellArguments = "-NoLogo -NoProfile -NonInteractive";
			public const Int32 RemoteCommandTimeout = 300;
			public const Int32 RemoteCommandChannelRetryInterval = 5;
		}

		/// <summary>Static virtual channel name is limited to 7 ANSI characters</summary>
		private const Int32 MaxChannelNameLength = 7;
		private readonly PluginWindows _plugin;
		private SettingsBll _xmlSettings;

		private Boolean _isThumbnail = Defaults.IsThumbnail;
		private Boolean _useMultipleMonitors = Defaults.UseMultipleMonitors;
		private Boolean _closeWindowAfterDisconnect = Defaults.CloseWindowAfterDisconnect;
		private RdpClient.SessionResizeMode _resizeMode = Defaults.ResizeMode;
		private String _user;
		private String _password;
		private String _domain;
		private Boolean _autoFillPasswordPrompt = Defaults.AutoFillPasswordPrompt;
		private Boolean _encryptPassword = Defaults.EncryptPassword;

		private Keys _altTab = Defaults.AltTab;
		private Keys _altShiftTab = Defaults.AltShiftTab;
		private Keys _altEsc = Defaults.AltEsc;
		private Keys _altSpace = Defaults.AltSpace;

		private Keys _ctrlEsc = Defaults.CtrlEsc;
		private Keys _ctrlAltDelete = Defaults.CtrlAltDelete;

		private Keys _fullScreen = Defaults.FullScreen;

		private Boolean _remoteCommandClientEnabled = Defaults.RemoteCommandClientEnabled;
		private Boolean _remoteCommandServerEnabled = Defaults.RemoteCommandServerEnabled;
		private String _remoteCommandChannelName = Defaults.RemoteCommandChannelName;
		private String _remoteCommandShell = Defaults.RemoteCommandShell;
		private String _remoteCommandShellArguments = Defaults.RemoteCommandShellArguments;
		private Int32 _remoteCommandTimeout = Defaults.RemoteCommandTimeout;
		private Int32 _remoteCommandChannelRetryInterval = Defaults.RemoteCommandChannelRetryInterval;

		/// <summary>RDP client settings</summary>
		internal SettingsBll XmlSettings
			=> this._xmlSettings ?? (this._xmlSettings = new SettingsBll(this._plugin));

		//TODO: So far it's just a stub
		[DefaultValue(Defaults.IsThumbnail)]
		internal Boolean IsThumbnail
		{
			get => this._isThumbnail;
			set => this.SetField(ref this._isThumbnail, value, nameof(this.IsThumbnail));
		}

		[Category("Appearance")]
		[DisplayName("Use multiple monitors")]
		[Description("Open Remote Desktop Connection on all monitors")]
		[DefaultValue(Defaults.UseMultipleMonitors)]
		public Boolean UseMultipleMonitors
		{
			get => this._useMultipleMonitors;
			set => this.SetField(ref this._useMultipleMonitors, value, nameof(this.UseMultipleMonitors));
		}

		[Category("Appearance")]
		[DisplayName("Close after disconnect")]
		[Description("Close the connection window after disconnecting from the remote server")]
		[DefaultValue(Defaults.CloseWindowAfterDisconnect)]
		public Boolean CloseWindowAfterDisconnect
		{
			get => this._closeWindowAfterDisconnect;
			set => this.SetField(ref this._closeWindowAfterDisconnect, value, nameof(this.CloseWindowAfterDisconnect));
		}

		[Category("Appearance")]
		[DisplayName("Session resize mode")]
		[Description(@"How the remote session is fitted into the window when the window is resized (applies to connections with ""Same as client area"" desktop size, open sessions are updated immediately):
Auto - Dynamic, then Reconnect, then SmartSizing
Dynamic - change remote resolution without reconnect (Windows 8.1 / Server 2012 R2 and newer)
Reconnect - reconnect with the new resolution
SmartSizing - scale the image without changing remote resolution
None - do not resize")]
		[DefaultValue(Defaults.ResizeMode)]
		public RdpClient.SessionResizeMode ResizeMode
		{
			get => this._resizeMode;
			set => this.SetField(ref this._resizeMode, value, nameof(this.ResizeMode));
		}

		#region Credentials
		[Category("Credentials")]
		[Description("The user name logon credential")]
		public String User
		{
			get => this._user;
			set => this.SetField(ref this._user, value, nameof(this.User));
		}

		[Category("Credentials")]
		[Description("The Remote Desktop ActiveX control password, in plaintext format")]
		[PasswordPropertyText(true)]
		public String Password
		{
			get => this._password;
			set => this.SetField(ref this._password, value, nameof(this.Password));
		}

		[Category("Credentials")]
		[Description("The domain to which the current user logs on")]
		public String Domain
		{
			get => this._domain;
			set => this.SetField(ref this._domain, value, nameof(this.Domain));
		}

		[Category("Credentials")]
		[DisplayName("Auto fill password prompt")]
		[Description(@"Automatically enter the stored connection password into the Windows Security dialog when the server policy requires the password to be entered manually (""Always prompt for password upon connection"").
The password is entered only once per connection attempt.")]
		[DefaultValue(Defaults.AutoFillPasswordPrompt)]
		public Boolean AutoFillPasswordPrompt
		{
			get => this._autoFillPasswordPrompt;
			set => this.SetField(ref this._autoFillPasswordPrompt, value, nameof(this.AutoFillPasswordPrompt));
		}

		[Category("Credentials")]
		[DisplayName("Encrypt password")]
		[Description(@"Store connection passwords in the settings encrypted for the current Windows user (DPAPI).
Encrypted passwords can't be decrypted by another user or on another computer.")]
		[DefaultValue(Defaults.EncryptPassword)]
		public Boolean EncryptPassword
		{
			get => this._encryptPassword;
			set => this.SetField(ref this._encryptPassword, value, nameof(this.EncryptPassword));
		}
		#endregion Credentials

		#region ALT hot keys
		[Category("ALT hot keys")]
		[DisplayName("ALT+TAB")]
		[Description("Key that, combined with ALT, sends ALT+TAB to the remote session to switch between programs (default: ALT+PAGE UP)")]
		[Editor(typeof(ShortcutKeysEditor),typeof(UITypeEditor))]
		[DefaultValue(Defaults.AltTab)]
		public Keys AltTab
		{
			get => this._altTab;
			set => this.SetField(ref this._altTab, value & Keys.KeyCode, nameof(this.AltTab));
		}

		[Category("ALT hot keys")]
		[DisplayName("ALT+SHIFT+TAB")]
		[Description("Key that, combined with ALT, sends ALT+SHIFT+TAB to the remote session to switch between programs in reverse order (default: ALT+PAGE DOWN)")]
		[Editor(typeof(ShortcutKeysEditor), typeof(UITypeEditor))]
		[DefaultValue(Defaults.AltShiftTab)]
		public Keys AltShiftTab
		{
			get => this._altShiftTab;
			set => this.SetField(ref this._altShiftTab, value & Keys.KeyCode, nameof(this.AltShiftTab));
		}

		[Category("ALT hot keys")]
		[DisplayName("ALT+ESC")]
		[Description("Key that, combined with ALT, sends ALT+ESC to the remote session to cycle through programs in the order they were started (default: ALT+INSERT)")]
		[Editor(typeof(ShortcutKeysEditor), typeof(UITypeEditor))]
		[DefaultValue(Defaults.AltEsc)]
		public Keys AltEsc
		{
			get => this._altEsc;
			set => this.SetField(ref this._altEsc, value & Keys.KeyCode, nameof(this.AltEsc));
		}

		[Category("ALT hot keys")]
		[DisplayName("ALT+SPACE")]
		[Description("Key that, combined with ALT, sends ALT+SPACE to the remote session to open the window system menu (default: ALT+DELETE)")]
		[Editor(typeof(ShortcutKeysEditor), typeof(UITypeEditor))]
		[DefaultValue(Defaults.AltSpace)]
		public Keys AltSpace
		{
			get => this._altSpace;
			set => this.SetField(ref this._altSpace, value & Keys.KeyCode, nameof(this.AltSpace));
		}
		#endregion ALT hot keys

		#region CTRL hot keys
		[Category("CTRL hot keys")]
		[DisplayName("CTRL+ESC")]
		[Description("Key that, combined with ALT, sends CTRL+ESC to the remote session to open the Start menu (default: ALT+HOME)")]
		[Editor(typeof(ShortcutKeysEditor), typeof(UITypeEditor))]
		[DefaultValue(Defaults.CtrlEsc)]
		public Keys CtrlEsc
		{
			get => this._ctrlEsc;
			set => this.SetField(ref this._ctrlEsc, value & Keys.KeyCode, nameof(this.CtrlEsc));
		}
		
		[Category("CTRL hot keys")]
		[DisplayName("CTRL+ALT+DEL")]
		[Description("Key that, combined with CTRL+ALT, sends CTRL+ALT+DEL to the remote session to open the Windows Security screen (default: CTRL+ALT+END)")]
		[Editor(typeof(ShortcutKeysEditor), typeof(UITypeEditor))]
		[DefaultValue(Defaults.CtrlAltDelete)]
		public Keys CtrlAltDel
		{
			get => this._ctrlAltDelete;
			set => this.SetField(ref this._ctrlAltDelete, value & Keys.KeyCode, nameof(this.CtrlAltDel));
		}

		[Category("CTRL hot keys")]
		[DisplayName("Full screen")]
		[Description("Key that, combined with CTRL+ALT, toggles the remote session between full screen and window mode (default: CTRL+ALT+BREAK)")]
		[Editor(typeof(ShortcutKeysEditor), typeof(UITypeEditor))]
		[DefaultValue(Defaults.FullScreen)]
		public Keys FullScreen
		{
			get => this._fullScreen;
			set => this.SetField(ref this._fullScreen, value & Keys.KeyCode, nameof(this.FullScreen));
		}
		#endregion CTRL hot keys

		#region Remote commands
		[Category("Remote commands")]
		[DisplayName("Client enabled")]
		[Description(@"Open the remote command virtual channel in new session windows, so PowerShell commands can be sent to the remote session.
Commands are executed only if this plugin is running in the remote session with ""Server enabled"" turned on.
Applies to session windows opened after the change.")]
		[DefaultValue(Defaults.RemoteCommandClientEnabled)]
		public Boolean RemoteCommandClientEnabled
		{
			get => this._remoteCommandClientEnabled;
			set => this.SetField(ref this._remoteCommandClientEnabled, value, nameof(this.RemoteCommandClientEnabled));
		}

		[Category("Remote commands")]
		[DisplayName("Server enabled")]
		[Description(@"Execute PowerShell commands received over the virtual channel when this plugin is running inside a remote desktop session.
WARNING: any command sent by the RDP client connected to this session is executed with the rights of the session user.")]
		[DefaultValue(Defaults.RemoteCommandServerEnabled)]
		public Boolean RemoteCommandServerEnabled
		{
			get => this._remoteCommandServerEnabled;
			set => this.SetField(ref this._remoteCommandServerEnabled, value, nameof(this.RemoteCommandServerEnabled));
		}

		[Category("Remote commands")]
		[DisplayName("Channel name")]
		[Description(@"Name of the static virtual channel (1-7 latin letters or digits). It must be the same on the local and on the remote computer.
Client side change applies to session windows opened after the change.")]
		[DefaultValue(Defaults.RemoteCommandChannelName)]
		public String RemoteCommandChannelName
		{
			get => this._remoteCommandChannelName;
			set
			{
				String name = String.IsNullOrEmpty(value) ? Defaults.RemoteCommandChannelName : value.Trim();
				if(!IsValidChannelName(name))
					throw new ArgumentException($"Channel name must contain 1-{MaxChannelNameLength} latin letters or digits", nameof(value));
				this.SetField(ref this._remoteCommandChannelName, name, nameof(this.RemoteCommandChannelName));
			}
		}

		[Category("Remote commands")]
		[DisplayName("Shell")]
		[Description("PowerShell executable on the remote computer that executes the received commands (powershell.exe or pwsh.exe)")]
		[DefaultValue(Defaults.RemoteCommandShell)]
		public String RemoteCommandShell
		{
			get => this._remoteCommandShell;
			set => this.SetField(ref this._remoteCommandShell, String.IsNullOrEmpty(value) ? Defaults.RemoteCommandShell : value.Trim(), nameof(this.RemoteCommandShell));
		}

		[Category("Remote commands")]
		[DisplayName("Shell arguments")]
		[Description("Additional arguments for the PowerShell executable on the remote computer. The command itself is passed by the plugin")]
		[DefaultValue(Defaults.RemoteCommandShellArguments)]
		public String RemoteCommandShellArguments
		{
			get => this._remoteCommandShellArguments;
			set => this.SetField(ref this._remoteCommandShellArguments, value ?? String.Empty, nameof(this.RemoteCommandShellArguments));
		}

		[Category("Remote commands")]
		[DisplayName("Timeout (sec)")]
		[Description("Maximum execution time of one command on the remote computer, in seconds. The process is stopped after this time. 0 - no limit")]
		[DefaultValue(Defaults.RemoteCommandTimeout)]
		public Int32 RemoteCommandTimeout
		{
			get => this._remoteCommandTimeout;
			set => this.SetField(ref this._remoteCommandTimeout, Math.Max(0, value), nameof(this.RemoteCommandTimeout));
		}

		[Category("Remote commands")]
		[DisplayName("Channel retry interval (sec)")]
		[Description("How often the remote computer tries to open the virtual channel while no RDP client with the channel is connected, in seconds")]
		[DefaultValue(Defaults.RemoteCommandChannelRetryInterval)]
		public Int32 RemoteCommandChannelRetryInterval
		{
			get => this._remoteCommandChannelRetryInterval;
			set => this.SetField(ref this._remoteCommandChannelRetryInterval, Math.Max(1, value), nameof(this.RemoteCommandChannelRetryInterval));
		}

		/// <summary>Static virtual channel name contains 1-7 ASCII letters or digits</summary>
		private static Boolean IsValidChannelName(String name)
		{
			if(name.Length == 0 || name.Length > MaxChannelNameLength)
				return false;
			foreach(Char ch in name)
				if(ch > 0x7F || !Char.IsLetterOrDigit(ch))
					return false;
			return true;
		}
		#endregion Remote commands

		internal PluginSettings(PluginWindows plugin)
			=> this._plugin = plugin;

		#region INotifyPropertyChanged
		public event PropertyChangedEventHandler PropertyChanged;
		private Boolean SetField<T>(ref T field, T value, String propertyName)
		{
			if(EqualityComparer<T>.Default.Equals(field, value))
				return false;

			field = value;
			this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
			return true;
		}
		#endregion INotifyPropertyChanged
	}
}