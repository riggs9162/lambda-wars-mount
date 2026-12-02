using System;

namespace Sandbox.Mounting.Source1;

public abstract partial class BaseMount
{
	internal IReadOnlyList<string> IndexedContentFiles() => index.Files.Keys.ToArray();

	internal void AddContentAlias( string original, string replacement )
	{
		lock ( indexLock )
		{
			if ( index.Files.ContainsKey( original ) || !index.Files.TryGetValue( replacement, out var source ) )
				return;
			index.Files.Add( original, source );
			if ( FileTypes.TryGetValue( Path.GetExtension( original ), out var resource ) )
				index.Resources.Add( (original, resource) );
		}
	}

	/// <summary>Indexes the embedded package of a map already in the current index.</summary>
	internal void IndexMapPackage( string mapPath )
	{
		SourceFile map;
		lock ( indexLock )
			map = index.Files[mapPath];
		var files = ReadMapPackage( map );
		lock ( indexLock )
			AddMapPackage( index, files );
	}

	/// <summary>Indexes a map's embedded package. Only its directory is read; each file is read from the map when opened.</summary>
	internal static void IndexMapPackage( FileIndex target, SourceFile map ) => AddMapPackage( target, ReadMapPackage( map ) );

	private static Dictionary<string, SourceFile> ReadMapPackage( SourceFile map )
	{
		using var stream = map.Open();
		var (offset, length) = LambdaWarsBsp.ReadLumpLocation( stream, 40 );
		var files = new Dictionary<string, SourceFile>( StringComparer.OrdinalIgnoreCase );
		foreach ( var entry in LambdaWarsMapPackage.ReadDirectory( stream, offset, length ) )
			files.Add( entry.Path, new SourceFile( entry.Path, null, new EmbeddedFile( map, entry ) ) );
		return files;
	}

	private static void AddMapPackage( FileIndex target, Dictionary<string, SourceFile> files )
	{
		var positions = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < target.Resources.Count; i++ )
			positions.TryAdd( target.Resources[i].Path, i );
		foreach ( var file in files )
		{
			target.Files[file.Key] = file.Value;
			target.TextureFrames.Remove( file.Key );
			target.TextureFrameErrors.Remove( file.Key );
			if ( !FileTypes.TryGetValue( Path.GetExtension( file.Key ), out var resource ) )
				continue;
			if ( positions.TryGetValue( file.Key, out var position ) )
				target.Resources[position] = (file.Key, resource);
			else
				target.Resources.Add( (file.Key, resource) );
		}
	}
}
