using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Plugin.RDP.Bll;
using Plugin.RDP.RemoteCommand;
using SAL.Flatbed;
using SAL.Windows;

namespace Plugin.RDP
{
	/// <summary>http://www.codeproject.com/KB/cs/RemoteDesktop_CSharpNET.aspx</summary>
	public class PluginWindows : IPlugin, IPluginSettings<PluginSettings>
	{
		private PluginSettings _settings;
		private Dictionary<String, DockState> _documentTypes;
		/// <summary>Executes commands received over the virtual channel when the plugin is running in a remote session</summary>
		private RemoteCommandServer _remoteCommandServer;

		internal ITraceSource Trace { get; }

		internal IHostWindows HostWindows { get; }

		/// <summary>Settings for interaction from the host</summary>
		Object IPluginSettings.Settings => this.Settings;

		/// <summary>Settings for interaction from the plugin</summary>
		public PluginSettings Settings
		{
			get
			{
				if(this._settings == null)
				{
					this._settings = new PluginSettings(this);
					this.HostWindows.Plugins.Settings(this).LoadAssemblyParameters(this._settings);
				}
				return this._settings;
			}
		}

		internal IMenuItem RdpClientMenu { get; set; }

		private Dictionary<String, DockState> DocumentTypes
		{
			get
			{
				if(this._documentTypes == null)
					this._documentTypes = new Dictionary<String, DockState>()
					{
						{ typeof(DocumentRdpClient).ToString(), DockState.Document },
						{ typeof(PanelRdpClient).ToString(), DockState.DockLeft },
					};
				return this._documentTypes;
			}
		}

		public PluginWindows(IHostWindows hostWindows, ITraceSource trace)
		{
			this.HostWindows = hostWindows ?? throw new ArgumentNullException(nameof(hostWindows));
			this.Trace = trace ?? throw new ArgumentNullException(nameof(trace));
		}

		public IWindow GetPluginControl(String typeName, Object args)
			=> this.CreateWindow(typeName, false, args);

		/// <summary>Executes the PowerShell script in the open session of the client with the specified name</summary>
		/// <param name="clientName">Name of the client in the connection tree (case insensitive)</param>
		/// <param name="script">PowerShell script to execute in the remote session</param>
		/// <param name="cancellationToken">Stops waiting for the result and stops the remote process</param>
		/// <exception cref="InvalidOperationException">Client is not connected, the name is ambiguous or the remote command server is not running in the session</exception>
		/// <exception cref="RemoteCommandException">The command is not executed or is interrupted</exception>
		public Task<RemoteCommandResult> ExecuteRemoteCommandAsync(String clientName, String script, CancellationToken cancellationToken = default)
		{
			if(String.IsNullOrEmpty(clientName))
				throw new ArgumentNullException(nameof(clientName));
			if(String.IsNullOrEmpty(script))
				throw new ArgumentNullException(nameof(script));

			DocumentRdpClient document = this.FindConnectedClient(clientName);
			return document.ExecuteRemoteCommandAsync(script, cancellationToken);
		}

		/// <summary>Searches the open session window of the connected client by name</summary>
		/// <exception cref="InvalidOperationException">Client is not connected or several connected clients have the same name</exception>
		private DocumentRdpClient FindConnectedClient(String clientName)
		{
			DocumentRdpClient result = null;
			foreach(IWindow wnd in this.HostWindows.Windows)
			{
				DocumentRdpClient document = wnd.Control as DocumentRdpClient;
				if(document?.Settings.TreeId == null || !document.Settings.IsConnected)
					continue;

				SettingsDataSet.TreeRow row = this.Settings.XmlSettings.GetTreeNode(document.Settings.TreeId.Value);
				if(row == null || !String.Equals(row.Name, clientName, StringComparison.OrdinalIgnoreCase))
					continue;

				if(result != null)
					throw new InvalidOperationException($"Several connected clients have the name {clientName}");
				result = document;
			}

			return result ?? throw new InvalidOperationException($"Client {clientName} is not connected");
		}

		/// <summary>Starts or stops the remote command server according to the settings</summary>
		private void UpdateRemoteCommandServer()
		{
			this._remoteCommandServer?.Dispose();
			this._remoteCommandServer = null;

			if(this.Settings.RemoteCommandServerEnabled)
			{//Started even in the console session: the channel is opened when the session is connected from an RDP client
				this._remoteCommandServer = new RemoteCommandServer(this);
				this._remoteCommandServer.Start();
			}
		}

		private void Settings_PropertyChanged(Object sender, PropertyChangedEventArgs e)
		{
			switch(e.PropertyName)
			{
			case nameof(PluginSettings.RemoteCommandServerEnabled):
			case nameof(PluginSettings.RemoteCommandChannelName):
			case nameof(PluginSettings.RemoteCommandChannelRetryInterval):
				if(this._remoteCommandServer != null || this.Settings.RemoteCommandServerEnabled)
					this.UpdateRemoteCommandServer();
				break;
			}
		}

		Boolean IPlugin.OnConnection(ConnectMode mode)
		{
			this.Settings.PropertyChanged += this.Settings_PropertyChanged;
			this.UpdateRemoteCommandServer();

			IHostWindows host = this.HostWindows;
			if(host == null)
				this.Trace.TraceEvent(TraceEventType.Error, 10, "Plugin {0} requires {1}", this, typeof(IHostWindows));
			else
			{
				IMenuItem menuTools = host.MainMenu.FindMenuItem("Tools");
				if(menuTools == null)
					this.Trace.TraceEvent(TraceEventType.Error, 10, "Menu item 'Tools' not found");
				else
				{
					this.RdpClientMenu = menuTools.Create("RDP Client");
					this.RdpClientMenu.Name = "Tools.RdpClient";
					this.RdpClientMenu.Click += (sender, e) => this.CreateWindow(typeof(PanelRdpClient).ToString(), true);
					menuTools.Items.Add(this.RdpClientMenu);
					return true;
				}
			}
			return false;
		}

		Boolean IPlugin.OnDisconnection(DisconnectMode mode)
		{
			this.Settings.PropertyChanged -= this.Settings_PropertyChanged;
			this._remoteCommandServer?.Dispose();
			this._remoteCommandServer = null;

			if(this.RdpClientMenu != null)
				this.HostWindows.MainMenu.Items.Remove(this.RdpClientMenu);
			return true;
		}

		internal IWindow CreateWindow(String typeName, Boolean searchForOpened, Object args = null)
			=> this.DocumentTypes.TryGetValue(typeName, out DockState state)
				? this.HostWindows.Windows.CreateWindow(this, typeName, searchForOpened, state, args)
				: null;

		internal IWindow CreateWindow<T, A>(A args) where T : class, IPluginSettings<A> where A : class
		{
			String type = typeof(T).ToString();
			return this.DocumentTypes.TryGetValue(type, out DockState state)
				? this.HostWindows.Windows.CreateWindow(this, type, true, state, args)
				: null;
		}
	}
}