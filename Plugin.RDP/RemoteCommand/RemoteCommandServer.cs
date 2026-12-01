using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using static Plugin.RDP.RemoteCommand.RemoteCommandProtocol;

namespace Plugin.RDP.RemoteCommand
{
	/// <summary>Remote end of the remote command virtual channel. Runs inside the remote desktop session and executes received commands</summary>
	internal sealed class RemoteCommandServer : IDisposable
	{
		/// <summary>Read timeout. The stop request is checked after each timeout</summary>
		private const Int32 ReadTimeout = 1000;
		/// <summary>Size of the read buffer. Static channel data is delivered in chunks of CHANNEL_CHUNK_LENGTH (1600) bytes</summary>
		private const Int32 ReadBufferSize = 64 * 1024;
		private const Int32 ERROR_IO_INCOMPLETE = 996;
		private const Int32 ERROR_SEM_TIMEOUT = 121;
		private const Int32 WAIT_TIMEOUT = 258;

		private readonly PluginWindows _plugin;
		private readonly String _channelName;
		private readonly Int32 _retryInterval;
		private readonly Thread _thread;
		private readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
		private readonly Object _writeLock = new Object();
		private readonly Dictionary<Int32, RemoteCommandExecutor> _commands = new Dictionary<Int32, RemoteCommandExecutor>();
		private IntPtr _channel = IntPtr.Zero;
		private Boolean _isDisposed;

		/// <summary>Creates the server with the channel settings captured from the plugin settings</summary>
		public RemoteCommandServer(PluginWindows plugin)
		{
			this._plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
			this._channelName = plugin.Settings.RemoteCommandChannelName;
			this._retryInterval = plugin.Settings.RemoteCommandChannelRetryInterval * 1000;
			this._thread = new Thread(this.Run)
			{
				IsBackground = true,
				Name = "RDP remote command server",
			};
		}

		/// <summary>Starts waiting for the RDP client with the remote command channel</summary>
		public void Start()
		{
			this._thread.Start();
			this._plugin.Trace.TraceEvent(TraceEventType.Information, 1, "Remote command server started. Waiting for the RDP client with the channel {0}", this._channelName);
		}

		public void Dispose()
		{
			if(this._isDisposed)
				return;

			this._isDisposed = true;
			this._stopEvent.Set();
			Boolean isStopped = !this._thread.IsAlive || this._thread.Join(ReadTimeout * 3);
			this.CancelAll();
			if(isStopped)
				this._stopEvent.Close();
			else//Thread still uses the stop event. It is a background thread, so it will not keep the host running
				this._plugin.Trace.TraceEvent(TraceEventType.Warning, 1, "Remote command server thread is not stopped in time");
		}

		private void Run()
		{
			Boolean isWaitingReported = false;
			while(!this._stopEvent.WaitOne(0))
			{
				IntPtr channel = Native.VirtualChannelOpen(Native.WTS_CURRENT_SERVER_HANDLE, Native.WTS_CURRENT_SESSION, this._channelName);
				if(channel == IntPtr.Zero)
				{//Session is not a remote desktop session or the client didn't register the channel
					if(!isWaitingReported)
					{
						isWaitingReported = true;
						this._plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "Remote command channel {0} is not available (error {1}). Retry every {2} sec", this._channelName, Marshal.GetLastWin32Error(), this._retryInterval / 1000);
					}
					this._stopEvent.WaitOne(this._retryInterval);
					continue;
				}

				isWaitingReported = false;
				this._plugin.Trace.TraceEvent(TraceEventType.Information, 1, "Remote command channel {0} is opened", this._channelName);
				lock(this._writeLock)
					this._channel = channel;

				try
				{
					this.Send(0, FrameKind.Ready, ProtocolVersion.ToString(CultureInfo.InvariantCulture));
					this.ReadChannel(channel);
				} catch(Exception exc)
				{//Background thread. Any exception would terminate the host
					this._plugin.Trace.TraceData(TraceEventType.Error, 1, exc);
				} finally
				{
					this.CancelAll();
					lock(this._writeLock)
						this._channel = IntPtr.Zero;
					Native.VirtualChannelClose(channel);
					this._plugin.Trace.TraceEvent(TraceEventType.Information, 1, "Remote command channel {0} is closed", this._channelName);
				}
			}
		}

		/// <summary>Reads the channel till it is closed by the client or the server is stopped</summary>
		private void ReadChannel(IntPtr channel)
		{
			Byte[] buffer = new Byte[ReadBufferSize];
			Decoder decoder = Encoding.Unicode.GetDecoder();//Keeps an odd byte or a half of surrogate pair till the next chunk
			Char[] chars = new Char[Encoding.Unicode.GetMaxCharCount(ReadBufferSize)];
			FrameReader reader = new FrameReader();

			while(!this._stopEvent.WaitOne(0))
			{
				if(!Native.VirtualChannelRead(channel, ReadTimeout, buffer, buffer.Length, out Int32 bytesRead))
				{
					Int32 error = Marshal.GetLastWin32Error();
					if(error == ERROR_IO_INCOMPLETE || error == ERROR_SEM_TIMEOUT || error == WAIT_TIMEOUT)
						continue;

					this._plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "Remote command channel {0} read failed with error {1}", this._channelName, error);
					return;//Client is disconnected
				}
				if(bytesRead == 0)
					continue;

				Int32 charCount = decoder.GetChars(buffer, 0, bytesRead, chars, 0);
				IEnumerable<Frame> frames;
				try
				{
					frames = reader.Append(new String(chars, 0, charCount));
				} catch(Exception exc) when(exc is FormatException || exc is OverflowException)
				{
					this._plugin.Trace.TraceEvent(TraceEventType.Warning, 1, "Invalid data received on the channel {0}: {1}", this._channelName, exc.Message);
					this.Send(0, FrameKind.Fault, "Invalid frame: " + exc.Message);
					continue;
				}

				foreach(Frame frame in frames)
					this.ProcessFrame(frame);
			}
		}

		private void ProcessFrame(Frame frame)
		{
			switch(frame.Kind)
			{
			case FrameKind.Execute:
				this.Execute(frame.RequestId, frame.Payload);
				break;
			case FrameKind.Cancel:
				RemoteCommandExecutor executor;
				lock(this._commands)
					this._commands.TryGetValue(frame.RequestId, out executor);
				executor?.Cancel();
				break;
			default:
				this.Send(frame.RequestId, FrameKind.Fault, $"Unexpected frame {frame.Kind}");
				break;
			}
		}

		private void Execute(Int32 requestId, String script)
		{
			PluginSettings settings = this._plugin.Settings;
			RemoteCommandExecutor executor = new RemoteCommandExecutor(requestId,
				settings.RemoteCommandShell,
				settings.RemoteCommandShellArguments,
				settings.RemoteCommandTimeout,
				(kind, payload) => this.OnExecutorFrame(requestId, kind, payload));

			lock(this._commands)
			{
				if(this._commands.ContainsKey(requestId))
				{
					this.Send(requestId, FrameKind.Fault, "Command with the same identifier is already running");
					return;
				}
				this._commands.Add(requestId, executor);
			}

			this._plugin.Trace.TraceEvent(TraceEventType.Verbose, 1, "Remote command {0} received ({1} chars)", requestId, script.Length);
			executor.Start(script);
		}

		private void OnExecutorFrame(Int32 requestId, FrameKind kind, String payload)
		{
			if(kind == FrameKind.Exit || kind == FrameKind.Fault)
				lock(this._commands)
					this._commands.Remove(requestId);
			this.Send(requestId, kind, payload);
		}

		/// <summary>Stops all running commands. Called when the channel is closed</summary>
		private void CancelAll()
		{
			List<RemoteCommandExecutor> executors;
			lock(this._commands)
			{
				executors = new List<RemoteCommandExecutor>(this._commands.Values);
				this._commands.Clear();
			}
			foreach(RemoteCommandExecutor executor in executors)
				executor.Cancel();
		}

		/// <summary>Writes the frame to the channel. Frames are not split, so output of parallel commands is not mixed</summary>
		private void Send(Int32 requestId, FrameKind kind, String payload)
		{
			Byte[] data = Encoding.Unicode.GetBytes(Encode(kind, requestId, payload));
			lock(this._writeLock)
			{
				if(this._channel == IntPtr.Zero)
					return;//Client is disconnected. Result is lost

				Int32 bytesWritten;
				if(!Native.VirtualChannelWrite(this._channel, data, data.Length, out bytesWritten) || bytesWritten != data.Length)
					this._plugin.Trace.TraceEvent(TraceEventType.Warning, 1, "Failed to write {0} to the channel {1} (error {2}, written {3} of {4} bytes)", kind, this._channelName, Marshal.GetLastWin32Error(), bytesWritten, data.Length);
			}
		}
	}
}