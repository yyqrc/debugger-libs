using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Security;
using Mono.Cecil;

namespace Mono.Debugging.Soft
{
	// Mono symbol file v50.0. Only the source names, compile unit ownership
	// and method tokens are needed here. The agent still owns line resolution.
	internal sealed class MdbSourceIndex
	{
		const long Magic = 0x45e82623fd7fa614;
		static readonly char[] PathSeparators = { '/', '\\' };
		readonly string assemblyPath;
		readonly Guid mvid;
		readonly int dataStart, dataEnd;
		readonly Table compileUnits, methods;
		readonly int[] sourceIds;
		readonly Dictionary<string, int> filenames = new Dictionary<string, int> (StringComparer.OrdinalIgnoreCase);
		readonly Dictionary<string, string[]> typesByFile = new Dictionary<string, string[]> (StringComparer.OrdinalIgnoreCase);
		List<uint>[] tokensBySource;

		struct Table
		{
			public int Count;
			public int Offset;
		}

		MdbSourceIndex (string assemblyPath, BinaryReader reader)
		{
			this.assemblyPath = assemblyPath;
			if (reader.ReadInt64 () != Magic || reader.ReadInt32 () != 50 || reader.ReadInt32 () != 0)
				throw new InvalidDataException ("Unsupported Mono symbol file");

			mvid = new Guid (reader.ReadBytes (16));
			var fileSize = reader.ReadInt32 ();
			dataStart = reader.ReadInt32 ();
			var dataSize = reader.ReadInt32 ();
			const int headerSize = 32 + 20 * sizeof (int);
			if (fileSize != reader.BaseStream.Length || dataStart < headerSize ||
				dataSize < 0 || (long) dataStart + dataSize > fileSize)
				throw new InvalidDataException ("Invalid Mono symbol file data section");
			dataEnd = dataStart + dataSize;

			compileUnits = ReadTable (reader, 8);
			var sources = ReadTable (reader, 8);
			methods = ReadTable (reader, 12);
			reader.BaseStream.Position = sources.Offset;
			var sourceOffsets = new int [sources.Count];
			for (int i = 0; i < sources.Count; i++) {
				var source = ReadIndex (reader.ReadInt32 (), sources.Count);
				sourceOffsets [source - 1] = reader.ReadInt32 ();
			}
			sourceIds = new int [sources.Count];
			for (int i = 0; i < sourceOffsets.Length; i++) {
				SeekToData (reader, sourceOffsets [i]);
				var path = reader.ReadString ();
				if (reader.BaseStream.Position > dataEnd)
					throw new InvalidDataException ("Invalid Mono symbol source name");
				var name = path.Substring (path.LastIndexOfAny (PathSeparators) + 1);
				if (!filenames.TryGetValue (name, out var id))
					filenames.Add (name, id = filenames.Count);
				sourceIds [i] = id;
			}
		}

		public static MdbSourceIndex TryOpen (string assemblyPath)
		{
			if (string.IsNullOrEmpty (assemblyPath))
				return null;
			try {
				using (var stream = OpenSymbols (assemblyPath))
				using (var mapped = MapSymbols (stream))
				using (var reader = new BinaryReader (mapped.CreateViewStream (0, stream.Length, MemoryMappedFileAccess.Read)))
					return new MdbSourceIndex (assemblyPath, reader);
			} catch (Exception ex) when (IsSymbolReadError (ex)) {
				return null;
			}
		}

		public string[] GetTypeNames (string filename, Func<Guid> getTargetMvid)
		{
			if (!filenames.TryGetValue (filename, out var source))
				return Array.Empty<string> ();
			if (typesByFile.TryGetValue (filename, out var names))
				return names;

			if (tokensBySource == null) {
				// Method headers and their table rows are far apart on disk. Mapping
				// the file avoids a FileStream buffer refill for every small seek.
				using (var stream = OpenSymbols (assemblyPath))
				using (var mapped = MapSymbols (stream))
				using (var reader = new BinaryReader (mapped.CreateViewStream (0, stream.Length, MemoryMappedFileAccess.Read))) {
					reader.BaseStream.Position = 16;
					if (new Guid (reader.ReadBytes (16)) != mvid)
						throw new InvalidDataException ("Mono symbol file changed");
					tokensBySource = ReadMethodTokens (reader);
				}
			}

			var candidates = new HashSet<string> (StringComparer.Ordinal);
			var tokens = tokensBySource [source];
			if (tokens != null) {
				using (var stream = File.Open (assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				using (var module = ModuleDefinition.ReadModule (stream, new ReaderParameters (ReadingMode.Deferred))) {
					if (module.Mvid != mvid)
						throw new InvalidDataException ("Mono symbols and assembly have different MVIDs");
					foreach (var token in tokens) {
						var method = module.LookupToken ((int) token) as MethodDefinition;
						if (method == null)
							throw new InvalidDataException ("Mono symbol method token is missing from the assembly");
						candidates.Add (method.DeclaringType.FullName.Replace ('/', '+'));
					}
				}
			}
			if (getTargetMvid () != mvid)
				throw new InvalidDataException ("Local Mono symbols do not match the loaded assembly");

			names = candidates.ToArray ();
			typesByFile.Add (filename, names);
			return names;
		}

		List<uint>[] ReadMethodTokens (BinaryReader reader)
		{
			var unitSources = new int [compileUnits.Count][];
			for (int i = 0; i < compileUnits.Count; i++) {
				reader.BaseStream.Position = compileUnits.Offset + i * 8;
				var unit = ReadIndex (reader.ReadInt32 (), compileUnits.Count);
				SeekToData (reader, reader.ReadInt32 ());
				var source = ReadLeb128 (reader);
				var includes = ReadLeb128 (reader);
				if (includes > dataEnd - reader.BaseStream.Position)
					throw new InvalidDataException ("Invalid Mono symbol include count");
				var files = new int [includes + 1];
				files [0] = GetSourceId (source);
				for (int j = 0; j < includes; j++)
					files [j + 1] = GetSourceId (ReadLeb128 (reader));
				unitSources [unit - 1] = includes == 0 ? files : files.Distinct ().ToArray ();
			}

			var index = new List<uint> [filenames.Count];
			reader.BaseStream.Position = methods.Offset;
			using (var table = new BinaryReader (new MemoryStream (reader.ReadBytes (methods.Count * 12), false))) {
				for (int i = 0; i < methods.Count; i++) {
					var token = table.ReadUInt32 ();
					if ((token & 0xff000000) != 0x06000000)
						throw new InvalidDataException ("Invalid Mono symbol method token");
					SeekToData (reader, table.ReadInt32 ());
					table.ReadInt32 (); // Line table offset. The protocol resolves lines.
					var files = unitSources [ReadIndex (ReadLeb128 (reader), compileUnits.Count) - 1];
					if (files == null)
						throw new InvalidDataException ("Invalid Mono symbol compile unit");
					foreach (var file in files) {
						var tokens = index [file] ?? (index [file] = new List<uint> ());
						tokens.Add (token);
					}
				}
			}
			return index;
		}

		int GetSourceId (int source)
		{
			return sourceIds [ReadIndex (source, sourceIds.Length) - 1];
		}

		Table ReadTable (BinaryReader reader, int rowSize)
		{
			var table = new Table { Count = reader.ReadInt32 (), Offset = reader.ReadInt32 () };
			var tableSize = reader.ReadInt32 ();
			if (table.Count < 0 || table.Offset < dataEnd || tableSize != (long) table.Count * rowSize ||
				(long) table.Offset + tableSize > reader.BaseStream.Length)
				throw new InvalidDataException ("Invalid Mono symbol table");
			return table;
		}

		static int ReadIndex (int index, int count)
		{
			if (index < 1 || index > count)
				throw new InvalidDataException ("Invalid Mono symbol table index");
			return index;
		}

		void SeekToData (BinaryReader reader, int offset)
		{
			if (offset < dataStart || offset >= dataEnd)
				throw new InvalidDataException ("Invalid Mono symbol data offset");
			reader.BaseStream.Position = offset;
		}

		int ReadLeb128 (BinaryReader reader)
		{
			int value = 0;
			for (int shift = 0; shift <= 28 && reader.BaseStream.Position < dataEnd; shift += 7) {
				var next = reader.ReadByte ();
				if (shift == 28 && next > 7)
					break;
				value |= (next & 0x7f) << shift;
				if ((next & 0x80) == 0)
					return value;
			}
			throw new InvalidDataException ("Invalid Mono symbol integer");
		}

		static FileStream OpenSymbols (string assemblyPath)
		{
			return File.Open (assemblyPath + ".mdb", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		}

		static MemoryMappedFile MapSymbols (FileStream stream)
		{
			return MemoryMappedFile.CreateFromFile (stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
		}

		public static bool IsSymbolReadError (Exception ex)
		{
			return ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
				ex is ArgumentException || ex is BadImageFormatException || ex is NotSupportedException || ex is SecurityException;
		}
	}
}
