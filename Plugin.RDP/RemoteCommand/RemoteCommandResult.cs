using System;

namespace Plugin.RDP.RemoteCommand
{
	/// <summary>Result of the command executed in the remote session</summary>
	public class RemoteCommandResult
	{
		/// <summary>Exit code of the remote process</summary>
		public Int32 ExitCode { get; }

		/// <summary>Standard output of the remote process</summary>
		public String Output { get; }

		/// <summary>Standard error of the remote process</summary>
		public String Error { get; }

		internal RemoteCommandResult(Int32 exitCode, String output, String error)
		{
			this.ExitCode = exitCode;
			this.Output = output ?? String.Empty;
			this.Error = error ?? String.Empty;
		}
	}
}