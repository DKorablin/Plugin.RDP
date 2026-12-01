using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Plugin.RDP.RDP;
using SAL.Flatbed;
using static Plugin.RDP.RemoteCommand.RemoteCommandProtocol;

namespace Plugin.RDP.RemoteCommand
{
	/// <summary>Local end of the remote command virtual channel. Sends commands to the remote session and collects their output</summary>
	internal sealed class RemoteCommandClient
	{
		/// <summary>Command sent to the server and waiting for the result</summary>
		private sealed class PendingCommand
		{
			public TaskCompletionSource<RemoteCommandResult> Completion { get; } = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);

			public StringBuilder Output { get; } = new StringBuilder();

			public StringBuilder Error { get; } = new StringBuilder();

			public CancellationTokenRegistration Registration { get; set; }
		}

		private readonly Control _owner;
		private readonly RdpClient _rdpClient;
		private readonly ITraceSource _trace;
		private readonly FrameReader _reader = new FrameReader();
		private readonly Dictionary<Int32, PendingCommand> _pending = new Dictionary<Int32, PendingCommand>();
		private readonly Object _pendingLock = new Object();
		private Int32 _lastRequestId;
		private volatile Boolean _isServerReady;

		/// <summary>Name of the static virtual channel registered on the RDP control</summary>
		public String ChannelName { get; }

		/// <summary>Remote command server announced that it is listening in the connected session</summary>
		public Boolean IsServerReady => this._isServerReady;

		/// <summary>Creates the client for the channel that is already registered by CreateVirtualChannels</summary>
		/// <param name="owner">Control that owns the RDP ActiveX. Used to marshal calls to the UI thread</param>
		public RemoteCommandClient(Control owner, RdpClient rdpClient, String channelName, ITraceSource trace)
		{
			this._owner = owner ?? throw new ArgumentNullException(nameof(owner));
			this._rdpClient = rdpClient ?? throw new ArgumentNullException(nameof(rdpClient));
			this.ChannelName = channelName ?? throw new ArgumentNullException(nameof(channelName));
			this._trace = trace ?? throw new ArgumentNullException(nameof(trace));
		}

		/// <summary>Sends the script to the remote session and waits for its completion</summary>
		/// <exception cref="InvalidOperationException">Remote command server is not running in the connected session</exception>
		public Task<RemoteCommandResult> ExecuteAsync(String script, CancellationToken cancellationToken)
		{
			if(String.IsNullOrEmpty(script))
				throw new ArgumentNullException(nameof(script));
			if(!this._isServerReady)
				throw new InvalidOperationException($"Remote command server is not running in the session {this._rdpClient.MsRdpClient.Server}. Turn on \"Remote commands → Server enabled\" in the plugin on the remote computer");
			if(cancellationToken.IsCancellationRequested)
				return Task.FromCanceled<RemoteCommandResult>(cancellationToken);

			Int32 requestId = Interlocked.Increment(ref this._lastRequestId);
			PendingCommand command = new PendingCommand();
			lock(this._pendingLock)
				this._pending.Add(requestId, command);

			if(cancellationToken.CanBeCanceled)
				command.Registration = cancellationToken.Register(() => this.CancelCommand(requestId, cancellationToken));

			this.Send(FrameKind.Execute, requestId, script);
			return command.Completion.Task;
		}

		/// <summary>Processes data received from the RDP control</summary>
		public void OnDataReceived(String channelName, String data)
		{
			if(!String.Equals(channelName, this.ChannelName, StringComparison.OrdinalIgnoreCase))
				return;

			IEnumerable<Frame> frames;
			try
			{
				frames = this._reader.Append(data);
			} catch(Exception exc) when(exc is FormatException || exc is OverflowException)
			{
				this._trace.TraceEvent(TraceEventType.Warning, 1, "Invalid data received on the channel {0} from {1}: {2}", this.ChannelName, this._rdpClient.MsRdpClient.Server, exc.Message);
				return;
			}

			foreach(Frame frame in frames)
				this.ProcessFrame(frame);
		}

		/// <summary>Session is disconnected. All running commands are failed</summary>
		public void OnDisconnected()
		{
			this._isServerReady = false;
			this._reader.Reset();
			this.FailAll("Remote session is disconnected");
		}

		private void ProcessFrame(Frame frame)
		{
			switch(frame.Kind)
			{
			case FrameKind.Ready:
				Int32 version;
				Boolean isSupported = Int32.TryParse(frame.Payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out version) && version == ProtocolVersion;
				this.FailAll("Remote command server is restarted");//Commands sent before the channel is reopened are lost on the server
				this._isServerReady = isSupported;
				if(isSupported)
					this._trace.TraceEvent(TraceEventType.Information, 1, "Remote command server is ready in the session {0}", this._rdpClient.MsRdpClient.Server);
				else
					this._trace.TraceEvent(TraceEventType.Warning, 1, "Remote command server in the session {0} uses protocol version {1}. Supported version: {2}", this._rdpClient.MsRdpClient.Server, frame.Payload, ProtocolVersion);
				break;
			case FrameKind.Output:
				this.AppendLine(frame.RequestId, frame.Payload, false);
				break;
			case FrameKind.Error:
				this.AppendLine(frame.RequestId, frame.Payload, true);
				break;
			case FrameKind.Exit:
				PendingCommand completed = this.RemoveCommand(frame.RequestId);
				if(completed != null)
				{
					if(!Int32.TryParse(frame.Payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out Int32 exitCode))
						exitCode = -1;
					completed.Completion.TrySetResult(new RemoteCommandResult(exitCode, completed.Output.ToString(), completed.Error.ToString()));
				}
				break;
			case FrameKind.Fault:
				PendingCommand failed = this.RemoveCommand(frame.RequestId);
				failed?.Completion.TrySetException(new RemoteCommandException(frame.Payload));
				if(failed == null)
					this._trace.TraceEvent(TraceEventType.Warning, 1, "Remote command server in the session {0} reported an error: {1}", this._rdpClient.MsRdpClient.Server, frame.Payload);
				break;
			default:
				this._trace.TraceEvent(TraceEventType.Warning, 1, "Unexpected frame {0} received on the channel {1}", frame.Kind, this.ChannelName);
				break;
			}
		}

		private void AppendLine(Int32 requestId, String line, Boolean isError)
		{
			PendingCommand command;
			lock(this._pendingLock)
				if(!this._pending.TryGetValue(requestId, out command))
					return;

			StringBuilder builder = isError ? command.Error : command.Output;
			lock(builder)
			{
				if(builder.Length > 0)
					builder.AppendLine();
				builder.Append(line);
			}
		}

		private void CancelCommand(Int32 requestId, CancellationToken cancellationToken)
		{
			PendingCommand command = this.RemoveCommand(requestId);
			if(command == null)
				return;

			command.Completion.TrySetCanceled(cancellationToken);
			if(this._isServerReady)
				this.Send(FrameKind.Cancel, requestId, null);
		}

		private PendingCommand RemoveCommand(Int32 requestId)
		{
			PendingCommand command;
			lock(this._pendingLock)
			{
				if(!this._pending.TryGetValue(requestId, out command))
					return null;
				this._pending.Remove(requestId);
			}
			command.Registration.Dispose();
			return command;
		}

		private void FailAll(String message)
		{
			List<PendingCommand> commands;
			lock(this._pendingLock)
			{
				commands = new List<PendingCommand>(this._pending.Values);
				this._pending.Clear();
			}

			foreach(PendingCommand command in commands)
			{
				command.Registration.Dispose();
				command.Completion.TrySetException(new RemoteCommandException(message));
			}
		}

		/// <summary>Sends the frame on the UI thread, because the RDP ActiveX can be used only from the thread that created it</summary>
		private void Send(FrameKind kind, Int32 requestId, String payload)
		{
			String frame = Encode(kind, requestId, payload);
			if(this._owner.InvokeRequired)
				this._owner.BeginInvoke((MethodInvoker)(() => this.SendOnChannel(kind, requestId, frame)));
			else
				this.SendOnChannel(kind, requestId, frame);
		}

		private void SendOnChannel(FrameKind kind, Int32 requestId, String frame)
		{
			try
			{
				this._rdpClient.MsRdpClient.SendOnVirtualChannel(this.ChannelName, frame);
			} catch(COMException exc)
			{
				this._trace.TraceEvent(TraceEventType.Warning, 1, "Failed to send {0} on the channel {1}: {2}", kind, this.ChannelName, exc.Message);
				if(kind == FrameKind.Execute)
					this.RemoveCommand(requestId)?.Completion.TrySetException(new RemoteCommandException($"Failed to send the command to the remote session: {exc.Message}", exc));
			}
		}
	}
}