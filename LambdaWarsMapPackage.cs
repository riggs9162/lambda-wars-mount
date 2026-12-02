using System;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Sandbox.Mounting.Source1;

/// <summary>
/// Reads the ZIP archive embedded in a Source BSP's pakfile lump. The central directory is read up front and each entry's bytes are read only when that entry is opened.
/// </summary>
internal static class LambdaWarsMapPackage
{
	/// <summary>Signature of the ZIP end of central directory record.</summary>
	private const uint EndOfCentralDirectorySignature = 0x06054b50;

	/// <summary>Signature of a ZIP central directory file header.</summary>
	private const uint CentralDirectorySignature = 0x02014b50;

	/// <summary>Signature of a ZIP local file header.</summary>
	private const uint LocalFileHeaderSignature = 0x04034b50;

	/// <summary>Size of the end of central directory record before its comment.</summary>
	private const int EndOfCentralDirectorySize = 22;

	/// <summary>Size of a central directory file header before its variable-length fields.</summary>
	private const int CentralDirectoryHeaderSize = 46;

	/// <summary>Size of a local file header before its variable-length fields.</summary>
	private const int LocalFileHeaderSize = 30;

	/// <summary>Largest archive comment the end of central directory record can carry.</summary>
	private const int MaxArchiveCommentLength = 65535;

	/// <summary>Largest number of records a map package may contain.</summary>
	private const int MaxEntryCount = 4096;

	/// <summary>Total uncompressed size, in bytes, that one map package may expand to.</summary>
	private const long ImportBudget = 64 * 1024 * 1024;

	/// <summary>General purpose flag bit 11, which marks file names as UTF-8.</summary>
	private const ushort Utf8NameFlag = 0x0800;

	/// <summary>ZIP compression method for stored (uncompressed) entries.</summary>
	private const int StoredMethod = 0;

	/// <summary>ZIP compression method for deflated entries.</summary>
	private const int DeflatedMethod = 8;

	/// <summary>
	/// One file in the embedded package, located through its central directory record.
	/// </summary>
	/// <param name="Path">Relative path using '/' separators.</param>
	/// <param name="LocalHeaderOffset">Offset of the local file header, absolute within the BSP stream.</param>
	/// <param name="CompressedLength">Number of bytes the package stores for this file.</param>
	/// <param name="Length">Uncompressed size of this file in bytes.</param>
	/// <param name="Method">ZIP compression method: 0 for stored or 8 for deflate.</param>
	internal readonly record struct Entry( string Path, long LocalHeaderOffset, long CompressedLength, long Length, int Method );

	/// <summary>
	/// Reads the central directory of the ZIP stored at [pakOffset, pakOffset+pakLength) of the BSP stream.
	/// </summary>
	/// <param name="bsp">A seekable stream over the whole BSP file. Its position is restored before returning.</param>
	/// <param name="pakOffset">Offset of the ZIP archive within the BSP stream.</param>
	/// <param name="pakLength">Size of the ZIP archive in bytes.</param>
	/// <returns>The file entries in archive order, with <see cref="Entry.LocalHeaderOffset"/> absolute within the BSP stream. Directory records are omitted.</returns>
	/// <exception cref="InvalidDataException">The archive is malformed, uses ZIP64 or several disks, or breaks the entry count, size budget or path rules.</exception>
	/// <exception cref="NotSupportedException">An entry uses a compression method other than stored or deflate.</exception>
	internal static IReadOnlyList<Entry> ReadDirectory( Stream bsp, long pakOffset, long pakLength )
	{
		if ( pakLength == 0 )
			return Array.Empty<Entry>();

		var position = bsp.Position;
		try
		{
			return ParseDirectory( bsp, pakOffset, pakLength );
		}
		finally
		{
			bsp.Position = position;
		}
	}

	/// <summary>
	/// Opens the contents of one entry as a read-only stream.
	/// </summary>
	/// <param name="bsp">The BSP stream. Ownership passes to the returned stream, and the stream is disposed here if opening fails.</param>
	/// <param name="entry">An entry returned by <see cref="ReadDirectory"/> for the same BSP file.</param>
	/// <returns>A seekable, read-only stream over the uncompressed bytes of the entry.</returns>
	/// <exception cref="InvalidDataException">The local header or data lies outside the BSP file, or the data disagrees with the directory.</exception>
	/// <exception cref="NotSupportedException">The entry uses a compression method other than stored or deflate.</exception>
	internal static Stream OpenEntry( Stream bsp, Entry entry )
	{
		try
		{
			var dataStart = ReadDataStart( bsp, entry );
			if ( entry.Method == StoredMethod )
				return OpenStored( bsp, entry, dataStart );
			if ( entry.Method == DeflatedMethod )
				return OpenDeflated( bsp, entry, dataStart );
			throw new NotSupportedException( $"Embedded resource {entry.Path} uses unsupported compression method {entry.Method}." );
		}
		catch
		{
			bsp.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Validates the pak region, then parses its end of central directory record and every file record it points to.
	/// </summary>
	/// <param name="bsp">A seekable stream over the whole BSP file.</param>
	/// <param name="pakOffset">Offset of the ZIP archive within the BSP stream.</param>
	/// <param name="pakLength">Size of the ZIP archive in bytes.</param>
	/// <returns>The file entries in archive order.</returns>
	private static List<Entry> ParseDirectory( Stream bsp, long pakOffset, long pakLength )
	{
		if ( pakOffset < 0 || pakLength < 0 || pakLength > bsp.Length - pakOffset )
			throw new InvalidDataException( "This map's embedded content lies outside the BSP file." );

		var (entryCount, directoryOffset, directoryLength) = ReadEndOfCentralDirectory( bsp, pakOffset, pakLength );
		if ( entryCount > MaxEntryCount )
			throw new InvalidDataException( "This map's embedded content exceeds 4096 files." );
		if ( directoryOffset > pakLength || directoryLength > pakLength - directoryOffset )
			throw new InvalidDataException( "This map's central directory lies outside its embedded content." );

		var directory = new byte[directoryLength];
		bsp.Position = pakOffset + directoryOffset;
		bsp.ReadExactly( directory );

		var entries = new List<Entry>( entryCount );
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var cursor = 0;
		long total = 0;
		for ( var index = 0; index < entryCount; index++ )
		{
			var header = directory.AsSpan( cursor );
			if ( header.Length < CentralDirectoryHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian( header ) != CentralDirectorySignature )
				throw new InvalidDataException( "This map's embedded content has a damaged central directory." );

			var flags = BinaryPrimitives.ReadUInt16LittleEndian( header[8..] );
			var method = (int)BinaryPrimitives.ReadUInt16LittleEndian( header[10..] );
			var compressedLength = (long)BinaryPrimitives.ReadUInt32LittleEndian( header[20..] );
			var length = (long)BinaryPrimitives.ReadUInt32LittleEndian( header[24..] );
			var nameLength = BinaryPrimitives.ReadUInt16LittleEndian( header[28..] );
			var extraLength = BinaryPrimitives.ReadUInt16LittleEndian( header[30..] );
			var commentLength = BinaryPrimitives.ReadUInt16LittleEndian( header[32..] );
			var localHeaderOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian( header[42..] );

			var recordLength = CentralDirectoryHeaderSize + nameLength + extraLength + commentLength;
			if ( recordLength > header.Length )
				throw new InvalidDataException( "This map's embedded content has a damaged central directory." );
			var encoding = ( flags & Utf8NameFlag ) != 0 ? Encoding.UTF8 : Encoding.Latin1;
			var path = NormalizeResourcePath( encoding.GetString( header.Slice( CentralDirectoryHeaderSize, nameLength ) ) );
			cursor += recordLength;

			if ( localHeaderOffset + compressedLength > pakLength )
				throw new InvalidDataException( $"Embedded resource data lies outside the package: {path}" );
			if ( path.EndsWith( '/' ) )
				continue;
			if ( method != StoredMethod && method != DeflatedMethod )
				throw new NotSupportedException( $"Embedded resource {path} uses unsupported compression method {method}." );
			if ( length > ImportBudget - total )
				throw new InvalidDataException( "This map's embedded content exceeds the 64 MiB import budget." );
			total += length;
			if ( !names.Add( path ) )
				throw new InvalidDataException( $"Duplicate or oversized embedded resource: {path}" );
			entries.Add( new Entry( path, pakOffset + localHeaderOffset, compressedLength, length, method ) );
		}
		return entries;
	}

	/// <summary>
	/// Scans the tail of the pak region backwards for the end of central directory record.
	/// </summary>
	/// <param name="bsp">A seekable stream over the whole BSP file.</param>
	/// <param name="pakOffset">Offset of the ZIP archive within the BSP stream.</param>
	/// <param name="pakLength">Size of the ZIP archive in bytes.</param>
	/// <returns>The entry count, and the central directory offset (relative to the pak start) and size.</returns>
	private static (int EntryCount, long DirectoryOffset, long DirectoryLength) ReadEndOfCentralDirectory( Stream bsp, long pakOffset, long pakLength )
	{
		var windowLength = (int)Math.Min( pakLength, EndOfCentralDirectorySize + MaxArchiveCommentLength );
		var window = new byte[windowLength];
		bsp.Position = pakOffset + pakLength - windowLength;
		bsp.ReadExactly( window );
		for ( var candidate = windowLength - EndOfCentralDirectorySize; candidate >= 0; candidate-- )
		{
			var end = window.AsSpan( candidate );
			if ( BinaryPrimitives.ReadUInt32LittleEndian( end ) != EndOfCentralDirectorySignature )
				continue;
			var commentLength = BinaryPrimitives.ReadUInt16LittleEndian( end[20..] );
			if ( candidate + EndOfCentralDirectorySize + commentLength > windowLength )
				continue;
			return ParseEndOfCentralDirectory( end );
		}
		throw new InvalidDataException( "This map's embedded content has no ZIP end of central directory record." );
	}

	/// <summary>
	/// Reads the fields of an end of central directory record and rejects ZIP64 and multi-disk archives.
	/// </summary>
	/// <param name="end">The record, starting at its signature.</param>
	/// <returns>The entry count, and the central directory offset (relative to the pak start) and size.</returns>
	private static (int EntryCount, long DirectoryOffset, long DirectoryLength) ParseEndOfCentralDirectory( ReadOnlySpan<byte> end )
	{
		var diskNumber = BinaryPrimitives.ReadUInt16LittleEndian( end[4..] );
		var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian( end[6..] );
		var entriesOnDisk = BinaryPrimitives.ReadUInt16LittleEndian( end[8..] );
		var entryCount = BinaryPrimitives.ReadUInt16LittleEndian( end[10..] );
		var directoryLength = BinaryPrimitives.ReadUInt32LittleEndian( end[12..] );
		var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian( end[16..] );
		if ( entryCount == 0xFFFF || directoryLength == 0xFFFFFFFF || directoryOffset == 0xFFFFFFFF )
			throw new InvalidDataException( "This map's embedded content uses ZIP64, which is not supported." );
		if ( diskNumber != 0 || directoryDisk != 0 || entriesOnDisk != entryCount )
			throw new InvalidDataException( "This map's embedded content spans several disks, which is not supported." );
		return ( entryCount, directoryOffset, directoryLength );
	}

	/// <summary>
	/// Converts a raw archive name to a relative path with '/' separators and rejects unsafe paths.
	/// </summary>
	/// <param name="name">The name as stored in the central directory.</param>
	/// <returns>The normalized path.</returns>
	/// <exception cref="InvalidDataException">The path is empty or whitespace, rooted, contains ':' or NUL, or has a '.' or '..' segment.</exception>
	private static string NormalizeResourcePath( string name )
	{
		var path = name.Replace( '\\', '/' );
		if ( string.IsNullOrWhiteSpace( path ) || path.StartsWith( '/' ) || path.Contains( ':' ) || path.Contains( '\0' )
			|| path.Split( '/' ).Any( part => part is "." or ".." ) )
			throw new InvalidDataException( $"Invalid embedded resource path: {path}" );
		return path;
	}

	/// <summary>
	/// Reads the local file header of an entry and returns the offset where its data begins.
	/// </summary>
	/// <param name="bsp">A seekable stream over the whole BSP file.</param>
	/// <param name="entry">The entry to locate.</param>
	/// <returns>The absolute offset of the entry's data within the BSP stream.</returns>
	private static long ReadDataStart( Stream bsp, Entry entry )
	{
		if ( entry.LocalHeaderOffset < 0 || entry.LocalHeaderOffset > bsp.Length - LocalFileHeaderSize )
			throw new InvalidDataException( $"Local header of embedded resource lies outside the BSP file: {entry.Path}" );
		bsp.Position = entry.LocalHeaderOffset;
		Span<byte> header = stackalloc byte[LocalFileHeaderSize];
		bsp.ReadExactly( header );
		if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != LocalFileHeaderSignature )
			throw new InvalidDataException( $"Invalid local header for embedded resource: {entry.Path}" );
		var nameLength = BinaryPrimitives.ReadUInt16LittleEndian( header[26..] );
		var extraLength = BinaryPrimitives.ReadUInt16LittleEndian( header[28..] );
		var dataStart = entry.LocalHeaderOffset + LocalFileHeaderSize + nameLength + extraLength;
		if ( entry.CompressedLength < 0 || dataStart + entry.CompressedLength > bsp.Length )
			throw new InvalidDataException( $"Data of embedded resource lies outside the BSP file: {entry.Path}" );
		return dataStart;
	}

	/// <summary>
	/// Opens a stored entry as a slice of the BSP stream. The slice takes ownership of the stream.
	/// </summary>
	/// <param name="bsp">The BSP stream.</param>
	/// <param name="entry">The stored entry.</param>
	/// <param name="dataStart">The absolute offset of the entry's data within the BSP stream.</param>
	/// <returns>A read-only slice over the entry's bytes.</returns>
	private static Stream OpenStored( Stream bsp, Entry entry, long dataStart )
	{
		if ( entry.CompressedLength != entry.Length )
			throw new InvalidDataException( $"Stored embedded resource has mismatched sizes: {entry.Path}" );
		return ArchiveFile.OpenSlice( bsp, dataStart, entry.Length );
	}

	/// <summary>
	/// Inflates a deflated entry into memory and disposes the BSP stream.
	/// </summary>
	/// <param name="bsp">The BSP stream. It is disposed once the compressed bytes are read.</param>
	/// <param name="entry">The deflated entry.</param>
	/// <param name="dataStart">The absolute offset of the entry's data within the BSP stream.</param>
	/// <returns>A stream over the inflated bytes.</returns>
	private static Stream OpenDeflated( Stream bsp, Entry entry, long dataStart )
	{
		var compressed = new byte[entry.CompressedLength];
		bsp.Position = dataStart;
		bsp.ReadExactly( compressed );
		var bytes = Inflate( compressed, entry );
		bsp.Dispose();
		return new MemoryStream( bytes, false );
	}

	/// <summary>
	/// Inflates raw deflate data and checks that it expands to exactly the entry's recorded uncompressed size.
	/// </summary>
	/// <param name="compressed">The raw deflate bytes of the entry.</param>
	/// <param name="entry">The entry whose uncompressed size the data must match.</param>
	/// <returns>The inflated bytes.</returns>
	private static byte[] Inflate( byte[] compressed, Entry entry )
	{
		var bytes = new byte[entry.Length];
		using var inflater = new DeflateStream( new MemoryStream( compressed, false ), CompressionMode.Decompress );
		var total = 0;
		while ( total < bytes.Length )
		{
			var read = inflater.Read( bytes, total, bytes.Length - total );
			if ( read == 0 )
				break;
			total += read;
		}
		if ( total != bytes.Length || inflater.ReadByte() != -1 )
			throw new InvalidDataException( $"Embedded resource does not inflate to its recorded size: {entry.Path}" );
		return bytes;
	}
}
