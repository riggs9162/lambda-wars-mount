using System;

namespace Sandbox.Mounting.Source1;

public sealed class LambdaWarsMount : BaseMount
{
	protected override string ContentDirectory => "lambdawars";
	public override string Ident => "lambda_wars";
	public override string Title => "Lambda Wars";
	public override long AppId => 270370;
	private readonly List<object> maps = new();
	private string activePackage;
	private string installationPath;
	private string requestedMap;
	private FileIndex installationIndex;
	private string installationIndexPath;
	private List<(string Path, object Descriptor, string Error)> installationCatalog = new();
	private FileIndex pendingInstallationIndex;
	private string pendingInstallationPath;
	private List<(string Path, object Descriptor, string Error)> pendingInstallationCatalog;
	private FileIndex pendingIndex;
	private FileIndex pendingIndexSource;
	private int? stagedMapModelCount;
	private List<(string Path, object Descriptor, string Error)> activeCatalog = new();
	internal int ContentRevision { get; private set; }
	internal string LoadingStage { get; private set; } = "";
	internal string ActiveMapId => activePackage is null ? "" : Path.GetFileNameWithoutExtension( activePackage );
	public LambdaWarsInstallationResolution InstallationSelection { get; private set; } = new();
	private readonly Dictionary<string, LambdaWarsPreparedMap> preparedMaps = new( StringComparer.OrdinalIgnoreCase );
	internal LambdaWarsImportBudget ActiveMapImportBudget { get; set; }
	internal bool ModelsEnabled => Environment.GetEnvironmentVariable( "LAMBDA_WARS_ENABLE_3D_IMPORT" ) != "0";
	internal bool MapsEnabled => Environment.GetEnvironmentVariable( "LAMBDA_WARS_ENABLE_MAP_IMPORT" ) != "0";
	internal bool FacialMorphsEnabled => Environment.GetEnvironmentVariable( "LAMBDA_WARS_ENABLE_FACIAL_MORPHS" ) == "1";

	protected override void Initialize( InitializeContext context )
	{
		IsInstalled = true;
		InstallationSelection = LambdaWarsInstallation.Resolve( null, Environment.GetEnvironmentVariable( "LAMBDA_WARS_GAME_PATH" ) );
		if ( !InstallationSelection.IsAvailable )
			return;

		var directory = Path.GetFullPath( InstallationSelection.InstallationPath );
		var retired = AdoptInstallationIndex( directory );
		var view = pendingIndex is not null && pendingIndexSource == installationIndex ? pendingIndex : installationIndex.CreateView();
		if ( view != pendingIndex )
			pendingIndex?.Dispose();
		pendingIndex = null;
		pendingIndexSource = null;
		InstallContentIndex( view );
		retired?.Dispose();
		activeCatalog = installationCatalog;
		LambdaWarsContentAliases.Apply( this );
		PrepareTextureFrames( CurrentIndex );
		installationPath = Path.GetFullPath( directory );
		ContentRevision++;
		IsInstalled = true;
	}

	/// <summary>
	/// Makes the installation's file index current, scanning the installation only when it changed. Every active index is a
	/// view of this one, so switching maps never scans the installation again. Returns the replaced index for disposal once
	/// nothing refers to its archives.
	/// </summary>
	private FileIndex AdoptInstallationIndex( string directory )
	{
		if ( pendingInstallationIndex is not null && string.Equals( pendingInstallationPath, directory, StringComparison.OrdinalIgnoreCase ) )
		{
			var replaced = installationIndex;
			installationIndex = pendingInstallationIndex;
			installationIndexPath = directory;
			installationCatalog = pendingInstallationCatalog;
			pendingInstallationIndex = null;
			pendingInstallationPath = null;
			pendingInstallationCatalog = null;
			return replaced;
		}
		if ( installationIndex is not null && string.Equals( installationIndexPath, directory, StringComparison.OrdinalIgnoreCase ) )
			return null;
		var scanned = PrepareContentIndex( InstallationSources( directory ) );
		try
		{
			installationCatalog = ReadMapCatalog( scanned );
		}
		catch
		{
			scanned.Dispose();
			throw;
		}
		var previous = installationIndex;
		installationIndex = scanned;
		installationIndexPath = directory;
		return previous;
	}

	private static IEnumerable<ContentSource> InstallationSources( string directory )
	{
		foreach ( var folder in new[] { "lambdawars", "swarm", "swarm_base", "platform" } )
		{
			var path = Path.Combine( directory, folder );
			if ( !System.IO.Directory.Exists( path ) )
				continue;

			yield return new( path, false );
			foreach ( var package in System.IO.Directory.EnumerateFiles( path, "*.vpk", SearchOption.TopDirectoryOnly ).OrderBy( path => path ) )
			{
				var stem = Path.GetFileNameWithoutExtension( package );
				if ( stem.EndsWith( "_dir", StringComparison.OrdinalIgnoreCase ) || !stem.Contains( '_' ) )
					yield return new( package, true );
			}
		}
	}

	internal Task StageInstallationAsync( string candidate ) => Task.Run( () =>
	{
		var selection = LambdaWarsInstallation.ResolveCandidate( candidate, null, Environment.GetEnvironmentVariable( "LAMBDA_WARS_GAME_PATH" ) );
		if ( !selection.IsAvailable )
			throw new InvalidDataException( selection.Status );
		LoadingStage = "Indexing installation files and reading texture headers";
		var prepared = PrepareContentIndex( InstallationSources( selection.InstallationPath ) );
		try
		{
			if ( prepared.Resources.Count == 0 || !prepared.Files.Keys.Any( path => path.StartsWith( "maps/", StringComparison.OrdinalIgnoreCase ) && path.EndsWith( ".bsp", StringComparison.OrdinalIgnoreCase ) ) )
				throw new InvalidDataException( "The selected installation contains no usable resources or BSP maps." );
			var catalog = ReadMapCatalog( prepared );
			if ( !catalog.Any( entry => entry.Descriptor is not null ) )
				throw new InvalidDataException( "The selected installation contains no readable original Lambda Wars maps." );
			LambdaWarsInstallation.SaveManualPath( candidate );
			pendingIndex?.Dispose();
			pendingIndex = null;
			pendingIndexSource = null;
			pendingInstallationIndex?.Dispose();
			pendingInstallationIndex = prepared;
			pendingInstallationPath = Path.GetFullPath( selection.InstallationPath );
			pendingInstallationCatalog = catalog;
			requestedMap = "";
			stagedMapModelCount = null;
			prepared = null;
		}
		finally
		{
			prepared?.Dispose();
		}
	} );

	internal async Task StageMapAsync( string mapId )
	{
		await Task.Run( () => SelectMap( mapId ) );
		if ( string.Equals( ActiveMapId, mapId, StringComparison.OrdinalIgnoreCase ) )
			return;
		var source = installationIndex ?? throw new InvalidOperationException( "The original installation has not been indexed." );
		LoadingStage = $"Preparing a clean content index for {mapId}";
		var (prepared, modelCount) = await Task.Run( () =>
		{
			var next = source.CreateView();
			try
			{
				var map = next.Files[$"maps/{mapId}.bsp"];
				IndexMapPackage( next, map );
				PrepareTextureFrames( next );
				using var stream = map.Open();
				return (next, LambdaWarsBsp.ReadLump( stream, 14 ).Length / 48);
			}
			catch
			{
				next.Dispose();
				throw;
			}
		} );
		pendingIndex?.Dispose();
		pendingIndex = prepared;
		pendingIndexSource = source;
		stagedMapModelCount = modelCount;
		requestedMap = mapId;
	}

	protected override void Shutdown()
	{
		activePackage = null;
		installationPath = null;
		preparedMaps.Clear();
		maps.Clear();
		activeCatalog = new();
		base.Shutdown();
	}

	internal void SelectMap( string mapId )
	{
		if ( string.IsNullOrWhiteSpace( mapId ) || mapId.Length > 128 || mapId.IndexOfAny( Path.GetInvalidFileNameChars() ) >= 0
			|| mapId.Contains( '/' ) || mapId.Contains( '\\' ) || mapId is "." or ".." )
			throw new InvalidDataException( "Select an original map ID from the installed content catalog." );
		if ( !MapsEnabled )
			throw new InvalidOperationException( "Original map loading is disabled for this process." );
		var path = $"maps/{mapId}.bsp";
		if ( !IndexedContentFiles().Contains( path, StringComparer.OrdinalIgnoreCase ) )
			throw new FileNotFoundException( $"The installed content does not contain map '{mapId}'." );
		using var source = OpenContentFile( path );
		if ( LambdaWarsBsp.ReadMetadata( source ).Starts.Count == 0 )
			throw new InvalidDataException( $"Original map '{mapId}' has no info_start_wars positions." );
	}

	/// <summary>Selects the entities the game reads from the catalog; every map exposes its color correction, the logic that scripts it and the buildings, units and no-build zones it places, and Overrun maps also expose their wave points and counters.</summary>
	private static bool IsCatalogEntity( string mapId, string classname ) => classname is "control_point" or "trigger_capture_area" or "scrap_marker"
		or "scrap_marker_small" or "func_nav_blocker" or "wars_population_listener"
		or "color_correction" or "color_correction_volume" or "fog_volume" or "logic_auto" or "logic_timer" or "logic_case" or "logic_relay"
		or "func_door" or "func_movelinear" or "trigger_nobuildings" or "func_brush_garrisonable"
		or "comb_mountableturret" or "rebels_mountableturret" or "floor_turret"
		|| classname.StartsWith( "build_", StringComparison.Ordinal ) || classname.StartsWith( "unit_", StringComparison.Ordinal )
		|| mapId.StartsWith( "or_", StringComparison.OrdinalIgnoreCase ) && classname is "overrun_manager" or "overrun_wave_spawnpoint"
			or "overrun_headcrabcannister_spawnpoint" or "math_counter";

	private List<(string Path, object Descriptor, string Error)> ReadMapCatalog( FileIndex files )
	{
		Stream Open( string name ) => files.Files.TryGetValue( name, out var source ) ? source.Open() : throw new FileNotFoundException( name );
		string PhysicalPath( string name ) => files.Files.TryGetValue( name, out var source ) && source.Package is null && source.Embedded is null ? source.Filename : null;
		var catalog = new List<(string Path, object Descriptor, string Error)>();
		var names = files.Files.Keys.Where( path => (path.StartsWith( "maps/hlw_", StringComparison.OrdinalIgnoreCase ) || path.StartsWith( "maps/or_", StringComparison.OrdinalIgnoreCase ))
			&& path.EndsWith( ".bsp", StringComparison.OrdinalIgnoreCase ) ).ToArray();
		foreach ( var name in names )
		{
			try
			{
				LoadingStage = $"Reading original map {catalog.Count + 1} of {names.Length}: {Path.GetFileNameWithoutExtension( name )}";
				using var source = Open( name );
				var bsp = LambdaWarsBsp.ReadMetadata( source );
				var staticProps = LambdaWarsStaticPropReader.Read( source );
				var id = Path.GetFileNameWithoutExtension( name );
				var overview = LambdaWarsMapOverview.Read( Open, Ident, id );
				var descriptor = new
				{
					Id = id,
					Title = id[(id.IndexOf( '_' ) + 1)..].Replace( '_', ' ' ),
					Fingerprint = LambdaWarsMapFingerprints.Get( PhysicalPath( name ), () => Open( name ) ),
					StaticPropCount = staticProps.PropCount,
					StaticPropModelCount = staticProps.ModelCount,
					Center = bsp.Bounds.Center,
					HalfSize = bsp.Bounds.Size * 0.5f,
					CameraBounds = LambdaWarsMapLoader.PlayableRegions( bsp ),
					ScenePath = $"mount://{Ident}/{name}.scene",
					PreviewPath = overview.IsValid ? overview.TexturePath : "",
					Overview = overview,
					Starts = bsp.Starts.Select( start => new { start.OwnerNumber, start.GroupName, start.Position, start.Rotation } ).ToArray(),
					NavigationLinks = id.StartsWith( "or_", StringComparison.OrdinalIgnoreCase )
						? bsp.OffMeshLinks().Select( link => new { link.Start, link.End, link.OneWay } ).ToArray() : [],
					Soundscapes = LambdaWarsMapSoundscapes.Entities( bsp ),
					SoundscapeTriggers = LambdaWarsMapSoundscapes.Triggers( bsp ),
					BoundaryBrushes = LambdaWarsMapSoundscapes.BoundaryBrushes( bsp ),
					Entities = bsp.Entities.Where( entity => IsCatalogEntity( id, entity.GetValueOrDefault( "classname", "" ) ) )
						.Select( entity => new
						{
							ClassName = entity.GetValueOrDefault( "classname", "" ),
							Position = LambdaWarsBsp.Vector( entity.GetValueOrDefault( "origin", "0 0 0" ) ),
							Rotation = LambdaWarsBsp.Angle( entity.GetValueOrDefault( "angles", "0 0 0" ) ),
							BoundsMins = bsp.EntityBounds( entity ).Mins,
							BoundsMaxs = bsp.EntityBounds( entity ).Maxs,
							KeyValues = entity,
							BuildingCountOutputs = bsp.BuildingCountOutputs.GetValueOrDefault( entity ) ?? Array.Empty<string>(),
							Outputs = bsp.ScriptOutputs.GetValueOrDefault( entity ) ?? new Dictionary<string, string[]>()
						} ).ToArray(),
					IsPlayable = false,
					CanPrepare = MapsEnabled && bsp.Starts.Count > 0,
					Error = !MapsEnabled
						? "Original map loading is disabled for this process."
						: bsp.Starts.Count == 0 ? "This original map has no info_start_wars positions." : ""
				};
				catalog.Add( (name, descriptor, "") );
			}
			catch ( Exception exception )
			{
				catalog.Add( (name, null, exception.Message) );
			}
		}
		LambdaWarsMapFingerprints.Save();
		return catalog;
	}

	protected override Task Mount( MountContext context )
	{
		context.Add( ResourceType.GameResource, "configuration.json", new LambdaWarsConfigurationLoader( null, () => installationPath ) );
		context.Add( ResourceType.GameResource, "configuration-apply.json", new LambdaWarsConfigurationLoader( null, () => installationPath, true ) );
		context.Add( ResourceType.GameResource, "map-selection.json", new LambdaWarsMapSelectionLoader() );
		context.Add( ResourceType.GameResource, "progress.json", new LambdaWarsProgressLoader() );
		context.Add( ResourceType.GameResource, "map-preparation.json", new LambdaWarsMapPreparationLoader() );
		context.Add( ResourceType.GameResource, "release-import-memory.source", new LambdaWarsImportMemoryRelease() );
		context.Add( ResourceType.GameResource, "sequence-catalog.source", new LambdaWarsSequenceCatalogLoader() );
		context.Add( ResourceType.GameResource, "sequence-tracks.source", new LambdaWarsSequenceTrackLoader() );
		var selectedMap = requestedMap ?? Environment.GetEnvironmentVariable( "LAMBDA_WARS_IMPORT_MAP" );
		var mapPath = $"maps/{selectedMap}.bsp";
		if ( MapsEnabled && IndexedContentFiles().Contains( mapPath, StringComparer.OrdinalIgnoreCase ) )
		{
			var modelCount = stagedMapModelCount;
			if ( modelCount is null )
			{
				IndexMapPackage( mapPath );
				PrepareTextureFrames( CurrentIndex );
				using var stream = OpenContentFile( mapPath );
				modelCount = LambdaWarsBsp.ReadLump( stream, 14 ).Length / 48;
			}
			activePackage = mapPath;
			for ( var modelIndex = 0; modelIndex < modelCount.Value; modelIndex++ )
				context.Add( ResourceType.Model, $"{mapPath}.scene.model_{modelIndex}", new LambdaWarsBspModelLoader( mapPath, modelIndex ) );
			context.Add( ResourceType.Model, $"{mapPath}.scene.sky", new LambdaWarsBspModelLoader( mapPath, 0, true ) );
			context.Add( ResourceType.Model, $"{mapPath}.scene.npcclip", new LambdaWarsBspModelLoader( mapPath, 0, brushLayer: LambdaWarsMapLoader.BrushLayer.NpcClip ) );
			context.Add( ResourceType.Model, $"{mapPath}.scene.grates", new LambdaWarsBspModelLoader( mapPath, 0, brushLayer: LambdaWarsMapLoader.BrushLayer.Grate ) );
			context.Add( ResourceType.Scene, $"{mapPath}.sky", new LambdaWarsMapLoader( mapPath, true ) );
		}
		base.Mount( context ).GetAwaiter().GetResult();
		IsMounted = true;
		maps.Clear();
		foreach ( var entry in activeCatalog )
		{
			if ( entry.Descriptor is null )
			{
				context.AddError( $"{entry.Path}: {entry.Error}" );
				continue;
			}
			context.Add( ResourceType.Scene, entry.Path, new LambdaWarsMapLoader( entry.Path ) );
			maps.Add( entry.Descriptor );
		}

		foreach ( var name in IndexedContentFiles().Where( path => path.StartsWith( "ui/", StringComparison.OrdinalIgnoreCase ) && Path.GetExtension( path ).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" ) )
			context.Add( ResourceType.Texture, name, new LambdaWarsImageLoader( name ) );

		var files = IndexedContentFiles();
		foreach ( var filename in files.Where( path => path.EndsWith( ".mdl", StringComparison.OrdinalIgnoreCase ) ) )
			context.Add( ResourceType.GameResource, filename + ".content.json", new LambdaWarsModelInfoLoader( filename ) );
		foreach ( var filename in files.Where( path => path.EndsWith( ".raw", StringComparison.OrdinalIgnoreCase ) ) )
			context.Add( ResourceType.Texture, filename, new LambdaWarsColorLookupLoader( filename ) );
		var companion = "models/structures/resistance/billet.dx90.vtx";
		context.Add( ResourceType.GameResource, "catalog.json", new LambdaWarsCatalogLoader( Json.Serialize( new
		{
			Version = 6,
			ContentRevision,
			ActiveMapId,
			SupportsLiveReload = true,
			Status = !InstallationSelection.IsAvailable ? InstallationSelection.Status
				: $"{InstallationSelection.Status} {maps.Count} maps indexed. " + (MapsEnabled && activePackage is not null
					? $"{selectedMap} is mounted; collision and navigation are checked during match loading."
					: MapsEnabled ? "Select an original map to prepare its content." : "Original map loading is disabled for this process."),
			InstallationPath = installationPath,
			IndexedFileCount = files.Count,
			ModelsEnabled,
			Diagnostic = (files.Contains( companion, StringComparer.OrdinalIgnoreCase )
				|| files.Contains( "models/structures/resistance/billet.vtx", StringComparer.OrdinalIgnoreCase ))
				? "Model companion-file check passed. 3D rendering still requires separate validation."
				: $"Model companion-file check failed: {companion}. Check and reapply the installation path in content settings.",
			Maps = maps
		} ) ) );
        return Task.CompletedTask;
	}

	internal LambdaWarsPreparedMap PrepareMapContent( string filename, LambdaWarsImportBudget budget )
	{
		if ( !MapsEnabled )
			throw new InvalidDataException( "Original 3D map conversion is disabled pending GPU validation." );
		if ( preparedMaps.TryGetValue( filename, out var existing ) )
			return existing;

		LambdaWarsBsp bsp;
		using ( var source = OpenContentFile( filename ) )
			bsp = LambdaWarsBsp.ReadForImport( source );
		PrepareMapPackage( filename );
		using var propSource = bsp.Open();
		var staticProps = LambdaWarsStaticPropReader.Read( propSource.BaseStream );
		budget.SetStage( "Checking static-prop dependencies" );
		var props = LambdaWarsStaticPropPreflight.Inspect( this, staticProps, budget.Check );
		if ( !props.IsValid )
			throw new InvalidDataException( $"Original map static-prop dependencies failed before rendering: {string.Join( "; ", props.Failures.Take( 3 ).Select( failure => $"{failure.ModelPath}: {failure.Message}" ) )}" );

		budget.SetStage( "Checking whole-map resource dependencies" );
		var resources = LambdaWarsMapResourcePreflight.Inspect( this, bsp, props, budget.Check );
		if ( !resources.IsValid )
			throw new InvalidDataException( $"Original map resources failed before rendering: {string.Join( "; ", resources.Failures.Take( 3 ).Select( failure => $"{failure.ModelPath}: {failure.Message}" ) )}" );

		var prepared = new LambdaWarsPreparedMap( bsp, staticProps, resources.DecodedUploadBytes );
		preparedMaps.Add( filename, prepared );
		return prepared;
	}

	/// <summary>Lets go of the complete BSP files kept for model loading. They are read again if another load needs them.</summary>
	internal void ReleasePreparedMaps() => preparedMaps.Clear();

	internal void PrepareMapPackage( string filename )
	{
		if ( string.Equals( activePackage, filename, StringComparison.OrdinalIgnoreCase ) )
			return;
		throw new InvalidOperationException( $"Select '{Path.GetFileNameWithoutExtension( filename )}' through the content mount before loading its battlefield." );
	}
}

internal sealed class LambdaWarsImageLoader( string filename ) : ResourceLoader<LambdaWarsMount>
{
	protected override object Load()
	{
		using var bitmap = Bitmap.CreateFromBytes( Host.GetFileBytes( filename ) );
		return bitmap.ToTexture();
	}
}



internal sealed class LambdaWarsCatalogLoader( string json ) : ResourceLoader<LambdaWarsMount>
{
	protected override object Load() => json;
}

/// <summary>Lets the sandboxed game read a model's sequence catalog when it first animates that model.</summary>
internal sealed class LambdaWarsSequenceCatalogLoader : ResourceLoader<LambdaWarsMount>
{
	protected override object Load() => (Func<string, string>)Host.ReadSequenceCatalog;
}

/// <summary>Lets the sandboxed game decode an animation track when it first plays that track.</summary>
internal sealed class LambdaWarsSequenceTrackLoader : ResourceLoader<LambdaWarsMount>
{
	protected override object Load() => (Func<string, int, Transform[]>)Host.ReadSequenceTrack;
}

internal sealed class LambdaWarsProgressLoader : ResourceLoader<LambdaWarsMount>
{
	protected override object Load() => Json.Serialize( new { Status = Host.LoadingStage } );
}
