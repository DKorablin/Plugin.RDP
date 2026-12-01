using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using static Plugin.RDP.RemoteCommand.RemoteCommandProtocol;

namespace Plugin.RDP.RemoteCommand
{
	/// <summary>Executes one received command in a new PowerShell process and reports its output</summary>
	internal sealed class RemoteCommandExecutor
	{
		/// <summary>Reads the script (UTF-8 in base64) from the standard input and runs it</summary>
		/// <remarks>
		/// Script is passed over stdin to avoid the command line length limit, execution policy for script files and temporary files.
		/// Bootstrap is passed with -Command, not with -EncodedCommand, because -EncodedCommand writes errors to stderr as CLIXML.
		/// It must not contain double quotes.
		/// </remarks>
		private const String Bootstrap = "$ProgressPreference='SilentlyContinue';"
			+ "[Console]::OutputEncoding=[Text.Encoding]::UTF8;"
			+ "$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd()));"
			+ "& ([ScriptBlock]::Create($s))";

		private readonly String _shell;
		private readonly String _shellArguments;
		private readonly Int32 _timeout;
		private readonly Action<FrameKind, String> _send;
		private readonly Object _processLock = new Object();
		private Process _process;
		private Boolean _isCancelled;

		/// <summary>Identifier of the request received from the client</summary>
		public Int32 RequestId { get; }

		/// <summary>Creates the executor for one request</summary>
		/// <param name="requestId">Identifier of the request received from the client</param>
		/// <param name="shell">PowerShell executable</param>
		/// <param name="shellArguments">Additional arguments for the PowerShell executable</param>
		/// <param name="timeout">Maximum execution time in seconds. 0 - no limit</param>
		/// <param name="send">Sends the frame for this request to the client. The last frame is always <see cref="FrameKind.Exit"/> or <see cref="FrameKind.Fault"/></param>
		public RemoteCommandExecutor(Int32 requestId, String shell, String shellArguments, Int32 timeout, Action<FrameKind, String> send)
		{
			this.RequestId = requestId;
			this._shell = shell ?? throw new ArgumentNullException(nameof(shell));
			this._shellArguments = shellArguments ?? String.Empty;
			this._timeout = timeout;
			this._send = send ?? throw new ArgumentNullException(nameof(send));
		}

		/// <summary>Starts the script in the background</summary>
		public void Start(String script)
			=> ThreadPool.QueueUserWorkItem(state => this.Run(script));

		/// <summary>Stops the running process. Fault is reported to the client</summary>
		public void Cancel()
		{
			lock(this._processLock)
			{
				this._isCancelled = true;
				this.KillProcess();
			}
		}

		private void Run(String script)
		{
			Boolean isTimedOut = false;
			try
			{
				using(Process process = new Process() { StartInfo = this.CreateStartInfo(), })
				{
					process.OutputDataReceived += (sender, e) => this.OnDataReceived(e.Data, FrameKind.Output);
					process.ErrorDataReceived += (sender, e) => this.OnDataReceived(e.Data, FrameKind.Error);

					lock(this._processLock)
					{
						if(this._isCancelled)
						{
							this._send(FrameKind.Fault, "Command is cancelled");
							return;
						}
						process.Start();
						this._process = process;
					}

					process.BeginOutputReadLine();
					process.BeginErrorReadLine();
					WriteScript(process, script);

					if(!process.WaitForExit(this._timeout > 0 ? this._timeout * 1000 : Timeout.Infinite))
					{
						isTimedOut = true;
						lock(this._processLock)
							this.KillProcess();
					}
					process.WaitForExit();//Waits till redirected output is read completely

					lock(this._processLock)
						this._process = null;

					if(isTimedOut)
						this._send(FrameKind.Fault, String.Format(CultureInfo.InvariantCulture, "Command is stopped after timeout of {0} sec", this._timeout));
					else if(this._isCancelled)
						this._send(FrameKind.Fault, "Command is cancelled");
					else
						this._send(FrameKind.Exit, process.ExitCode.ToString(CultureInfo.InvariantCulture));
				}
			} catch(Exception exc)
			{//Runs on the thread pool, so any exception must be reported to the client instead of crashing the host
				this._send(FrameKind.Fault, $"Failed to execute the command with {this._shell}: {exc.Message}");
			}
		}

		private ProcessStartInfo CreateStartInfo()
		{
			Encoding utf8 = new UTF8Encoding(false);
			return new ProcessStartInfo(this._shell, (this._shellArguments + " -Command \"" + Bootstrap + "\"").Trim())
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				StandardOutputEncoding = utf8,
				StandardErrorEncoding = utf8,
			};
		}

		/// <summary>Passes the script in base64, so it does not depend on the console input code page</summary>
		private static void WriteScript(Process process, String script)
		{
			try
			{
				process.StandardInput.Write(Convert.ToBase64String(Encoding.UTF8.GetBytes(script)));
				process.StandardInput.Close();
			} catch(IOException)
			{
				//Process exited before the script was passed. Exit code and error output are reported
			}
		}

		/// <summary>Sends the output line. Null is received when the stream is closed</summary>
		private void OnDataReceived(String line, FrameKind kind)
		{
			if(line != null)
				this._send(kind, line);
		}

		/// <summary>Kills the running process. Must be called under <see cref="_processLock"/></summary>
		private void KillProcess()
		{
			if(this._process == null)
				return;

			try
			{
#if NETFRAMEWORK
				this._process.Kill();
#else
				this._process.Kill(true);
#endif
			} catch(Exception exc) when(exc is InvalidOperationException || exc is Win32Exception)
			{
				//Process is already exited
			}
		}
	}
}