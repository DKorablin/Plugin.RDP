using System;

namespace Plugin.RDP.RemoteCommand
{
	/// <summary>The remote command was not executed or was interrupted</summary>
	public class RemoteCommandException : Exception
	{
		public RemoteCommandException()
		{ }

		public RemoteCommandException(String message)
			: base(message)
		{ }

		public RemoteCommandException(String message, Exception innerException)
			: base(message, innerException)
		{ }
	}
}