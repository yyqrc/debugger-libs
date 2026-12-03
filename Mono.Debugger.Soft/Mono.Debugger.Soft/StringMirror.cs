using System;
using System.Collections;

namespace Mono.Debugger.Soft
{
	public class StringMirror : ObjectMirror {

		volatile int length;
		volatile Preview preview;

		sealed class Preview {
			public readonly string Content;
			public readonly int Length;

			public Preview (string content, int length) {
				Content = content;
				Length = length;
			}
		}

		internal StringMirror (VirtualMachine vm, long id) : base (vm, id) {
			length = -1;
		}

		internal StringMirror (VirtualMachine vm, long id, TypeMirror type, AppDomainMirror domain) : base (vm, id, type, domain) {
			length = -1;
		}

		public string Value {
			get {
				return vm.conn.String_GetValue (id);
			}
		}

		internal int CachedLength => length;

		internal void CachePreview (string content, int fullLength) {
			if (vm.Version.AtLeast (2, 10))
				length = fullLength;
			preview = new Preview (content, fullLength);
		}

		public bool TryGetPreview (int maxLength, out string content, out bool truncated) {
			var cached = preview;
			if (cached != null && maxLength >= 0 && cached.Content.Length >= Math.Min (maxLength, cached.Length)) {
				truncated = cached.Length > maxLength;
				content = cached.Content.Substring (0, Math.Min (maxLength, cached.Length));
				return true;
			}
			content = null;
			truncated = false;
			return false;
		}

		// Since protocol version 2.10
		public int Length {
			get {
				if (length == -1)
					length = vm.conn.String_GetLength (id);
				return length;
			}
		}

		// Since protocol version 2.10
		public char[] GetChars (int index, int length) {
			// re-ordered to avoid possible integer overflow
			if (index > Length - length)
				throw new ArgumentException (Locale.GetText (
					"index and length do not specify a valid range in string."));

			return vm.conn.String_GetChars (id, index, length);
		}
	}
}
