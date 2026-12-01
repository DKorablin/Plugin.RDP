using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Plugin.RDP.RemoteCommand
{
	/// <summary>Framing of the messages sent over the remote command virtual channel</summary>
	/// <remarks>Frame layout: &lt;Kind&gt;:&lt;RequestId&gt;:&lt;PayloadLength&gt;:&lt;Payload&gt;. Length is in UTF-16 chars, because the channel transfers BSTR strings</remarks>
	internal static class RemoteCommandProtocol
	{
		/// <summary>Version of the protocol announced by the server in the <see cref="FrameKind.Ready"/> frame</summary>
		public const Int32 ProtocolVersion = 1;

		/// <summary>Type of the message</summary>
		public enum FrameKind
		{
			/// <summary>Client → server: run the script from the payload</summary>
			Execute,
			/// <summary>Client → server: stop the running command</summary>
			Cancel,
			/// <summary>Server → client: server opened the channel and is ready to accept commands. Payload is the protocol version</summary>
			Ready,
			/// <summary>Server → client: line of the standard output</summary>
			Output,
			/// <summary>Server → client: line of the standard error</summary>
			Error,
			/// <summary>Server → client: command is finished. Payload is the exit code</summary>
			Exit,
			/// <summary>Server → client: command failed to start, timed out, was cancelled or the request was invalid</summary>
			Fault,
		}

		/// <summary>One decoded message</summary>
		public struct Frame
		{
			public FrameKind Kind { get; }

			public Int32 RequestId { get; }

			public String Payload { get; }

			public Frame(FrameKind kind, Int32 requestId, String payload)
			{
				this.Kind = kind;
				this.RequestId = requestId;
				this.Payload = payload ?? String.Empty;
			}
		}

		private const Char Separator = ':';

		/// <summary>Encodes the message to the frame</summary>
		public static String Encode(FrameKind kind, Int32 requestId, String payload)
		{
			payload = payload ?? String.Empty;
			return String.Concat(
				((Int32)kind).ToString(CultureInfo.InvariantCulture), Separator.ToString(),
				requestId.ToString(CultureInfo.InvariantCulture), Separator.ToString(),
				payload.Length.ToString(CultureInfo.InvariantCulture), Separator.ToString(),
				payload);
		}

		/// <summary>Reassembles frames from the chunks received from the virtual channel</summary>
		public class FrameReader
		{
			/// <summary>Header can't be longer than 3 numbers with separators</summary>
			private const Int32 MaxHeaderLength = 40;
			private readonly StringBuilder _buffer = new StringBuilder();

			/// <summary>Appends the received chunk and returns all frames that are completely received</summary>
			/// <exception cref="FormatException">Data is not a remote command frame. The buffer is cleared</exception>
			public IEnumerable<Frame> Append(String chunk)
			{
				if(!String.IsNullOrEmpty(chunk))
					this._buffer.Append(chunk);

				List<Frame> result = new List<Frame>();
				while(this.TryReadFrame(out Frame frame))
					result.Add(frame);
				return result;
			}

			/// <summary>Clears partially received data. Called when the channel is reopened</summary>
			public void Reset()
				=> this._buffer.Clear();

			private Boolean TryReadFrame(out Frame frame)
			{
				frame = default;
				Int32 position = 0;
				if(!this.TryReadNumber(ref position, out Int32 kind)
					|| !this.TryReadNumber(ref position, out Int32 requestId)
					|| !this.TryReadNumber(ref position, out Int32 length))
					return false;

				if(length < 0 || !Enum.IsDefined(typeof(FrameKind), kind))
					this.Fail("Invalid frame header");
				if(this._buffer.Length - position < length)
					return false;

				frame = new Frame((FrameKind)kind, requestId, this._buffer.ToString(position, length));
				this._buffer.Remove(0, position + length);
				return true;
			}

			/// <summary>Reads the number terminated by the separator</summary>
			/// <returns>False if the number is not completely received yet</returns>
			private Boolean TryReadNumber(ref Int32 position, out Int32 value)
			{
				value = 0;
				Int32 start = position;
				while(position < this._buffer.Length)
				{
					Char ch = this._buffer[position];
					if(ch == Separator)
					{
						if(position == start)
							this.Fail("Empty number in the frame header");

						position++;
						return true;
					}

					if(ch < '0' || ch > '9' || position >= MaxHeaderLength)
						this.Fail("Invalid character in the frame header");

					value = checked(value * 10 + (ch - '0'));
					position++;
				}
				return false;
			}

			private void Fail(String message)
			{
				this._buffer.Clear();
				throw new FormatException(message);
			}
		}
	}
}