# Registry.Adapters.Testing

Test doubles for the ports that `Registry.Adapters` implements. Test projects only.

## FakeDdbWrapper

An `IDdbWrapper` that never loads native libddb. It replays the libddb contract fixtures that
DroneDB records in `tests/contract/` (vendored in `Contract/`, see `Contract/README.md` for every
call and normalisation):

* Any dataset folder stands for the contract dataset. `<root>` becomes the caller's folder,
  `DDBInfo` depths are computed from the caller's absolute path (libddb `io::Path::depth`), the
  normalised meta ids (`"<volatile>"`) become stable UUIDs derived from path, key and data
  (`FakeDdbWrapper.MetaId`), and the recorded STAC roots and collection id become the caller's.
* A call is answered only when a fixture records it. The build status is per path, so any subset
  of the recorded paths is answered; `GetEntry` of a path that is not in the contract index returns
  `null` (libddb's not-found answer). Outputs go through the same Json.NET deserialization as the
  native adapter.
* Every other call throws `NotSupportedException` naming the call: the fake never returns a default.
  Override a call with `new Mock<FakeDdbWrapper> { CallBase = true }` (every member is virtual), as
  `RegistryWebFactory.DdbWrapper` does, or record a fixture in DroneDB and serve it here.
* `FakeDdbWrapper.RasterInfo(params string[] indexLayer)` is the `raster-info` fixture with the given
  `indexLayer` (the spectral indices libddb lists for a raster; the fixture's own RGB raster lists none), for a test that
  overrides `GetRasterInfo` to answer for a multispectral raster the fixtures do not record.
* The fake has no state: the fixtures are one recorded sequence, so a meta add does not change a
  later meta list.

Served: `GetVersion`, `TileMimeType`, `ThumbnailMimeType`, `Add` (the recorded add), `Info`,
`GetEntry`, `List`, `ListEntries`, `ListEntrySummaries`, `GetBuildArtifacts` (per path, like the
build-artifacts fixture), `ResolveBuildFile` (the recorded file; null for an unknown hash),
`GetEntryTypes`, `CopyBuildArtifacts`, `GetPendingBuildInfo`, `IsBuildPending`, `MetaAdd`, `MetaSet`,
`MetaGet`, `MetaUnset`, `MetaRemove`, `MetaList`, `MetaDump`, `Stac`, `StacItemCollection`,
`GetRasterInfo`, `GetRasterMetadata`, `CleanupCache` (with no options: the recorded cleanup with libddb's default
ages). The `pending-build-info` and `build-artifacts-pending` fixtures
record another dataset: read them with `ContractFixture.Load(...)`.

## FakeDdbRuntime

An `IDdbRuntime` that never loads libddb: `Capabilities` is the `capabilities` fixture,
`GetEffectiveConfig` the `effective-config` fixture, and the lifecycle calls (`Configure`,
`SetLogSink`, `RegisterProcess`, `Shutdown`) are recorded in order, so a test can check the order a
host makes them in; every call but `Shutdown` after `Shutdown` throws, as libddb refuses it.
`RegistryWebFactory.DdbRuntime` is the one its host uses.

`Registry.Web.UnitTest/Contract/FakeDdbWrapperTests.cs` checks that every vendored fixture is
served (or listed as not served).

## PendingMarkers

`PendingMarkers.Of(path, hash, lastAttempt, missingDependencies...)` builds a `PendingBuildInfo` as
libddb reports it: `RetryAfter` = `lastAttempt` + `LibddbRetryBackoffSeconds` (60, ddb.h "Build
manifest"). The constant is test data only: Registry reads `retryAfter` and keeps no copy of the
rule; `Abi11ContractTests` checks that libddb still applies it.

## Vendored contract files

`Contract/` holds `README.md`, `schemas/`, `fixtures/` and `vectors/` of DroneDB `tests/contract/`, byte for
byte, embedded in the assembly (`ContractFiles`). `Contract/SOURCE` records the DroneDB commit and
the sha256 of every vendored file; `Contract/.gitattributes` keeps git from converting line endings.
`Registry.Web.UnitTest/Contract/ContractSourceTests.cs` fails when a file differs from `SOURCE`,
when a file is missing or when an unlisted file is added, so the fixtures change only on purpose.

### Updating the fixtures

1. In DroneDB, the fixture change is committed (see "Changing an output" in `Contract/README.md`).
2. From the Registry root:

   ```sh
   Registry.Adapters.Testing/update-contract.sh <path to a DroneDB clone> <DroneDB commit>
   ```

   It copies the files with `git archive` (the committed bytes of that commit, whatever the
   checkout) and rewrites `Contract/SOURCE`.
3. Review `git diff Registry.Adapters.Testing/Contract`, run the Registry.Web.UnitTest contract
   tests (`dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~Registry.Web.Test.Contract"`),
   adapt `FakeDdbWrapper` to new or changed fixtures and list the update below.

### Updates

* 2026-10-21: first vendoring, DroneDB `d5500af5b66d5d2f804c4441ab0ac334cdb666c4` (libddb 1.12.2).
* 2026-10-21: DroneDB `66390f4ed8e68abdbd9e67a3c500d81d38ddd922`, README only (`release_deb` -> `release_assets`), no fixture or schema change.
* 2026-10-21: DroneDB `c1a9515058c8c0b98bdf80594253441cface0fbc` (DroneDB 2.0.0, libddb ABI 1.1): `vectors/`
  (`entry-paths.json`, the `DDBNormalizePath` golden vectors) is vendored too; 14 new fixtures and 11 new
  schemas (build artifacts, entry types, resolve/copy build files, capabilities, effective config, list
  entries with build, normalize path, data-only STAC); the STAC collection and item schemas changed.
* 2026-10-22: DroneDB `6b9daee968412f7c1485ea0d3f6c0c3bf14af568`: the build object
  (`build-artifacts`, `build-artifacts-pending`, `list-entries-ex`) and `pending-build-info` gain
  `retryAfter` (required in both schemas; volatile next to `lastAttempt` in the two pending fixtures).
  `PendingBuildInfo.RetryAfter` and `EntryBuild.RetryAfter` read it, required.
* 2026-10-23: DroneDB `77f088efab98e982cf1a0258869850d8c16a9526`: `entry-types` reports `thumbnail: "file"` for
  `Panorama` and `GeoPanorama` (was `"none"`; `Video` and `GeoVideo` stay `"none"`), so the thumbnail endpoints
  render panoramas again. The commits since the last vendoring (`6b9daee`) that touch `tests/contract` are that
  one and a README-only one (the CI note: DroneDB no longer runs Registry's contract tests); no other fixture or
  schema changed.
* 2026-10-24: DroneDB `c5633bbe5e2ac474d86f580a9b42f9bbc366c137` (DroneDB 2.0.0 is ONE version: the library, its
  C ABI and the release share it, so libddb is ABI 2.0). The commits since the last vendoring (`77f088e`) change
  only `fixtures/capabilities.json` (`abi` is `{"major": 2, "minor": 0}`) and the descriptions of seven schemas
  (`capabilities`, `entry-types`, `build-artifacts`, `build-file`, `copy-build-artifacts`, `effective-config`,
  `list-entries-ex`: "new in 2.0" instead of "ABI 1.1"); `capabilities.schema.json` requires `abi.major >= 2`.
  The raster, colormap and index fixtures did not change. `DdbAbi` requires libddb 2.x.
* 2026-10-24: DroneDB `d3b4945db9069b90da5ba1a9f3a707bec8a94121`: `raster-info` gains `indexLayer` (required in the
  schema: the subset of `NDVI`, `NDRE`, `NDWI`, `SAVI`, `EVI` the WMS vegetation-index layer renders from the raster, in that
  order, `[]` when none; the fixture's RGB raster lists none). The commits since the last vendoring (`c5633bb`) change
  no other contract file. WMS reads the list instead of its own band-count rule (`IRasterIndexCatalog`).
* 2026-10-24: DroneDB `58a55a560dabf7633fad904ddb11d8a00edb4e98` (the pinned build): no file changes since `d3b4945` (a test-only
  fix), SOURCE names the pinned commit.
* 2026-10-24: DroneDB `2c9508aff26c63321fb5821ca2ac8e3041d7c221`: `effective-config` has `gdalCacheMb` (integer
  16..1048576 MiB, in `settings` and in `sources`, both required by the schema; the fixture sets 256 through `DDBConfigure`), so a libddb
  built before `36d2b54` no longer matches this fixture and schema; `capabilities` lists 13 more `cancellable` exports (26 in all:
  the raster analysis exports, `DDBCalculateVolume`, `DDBDetectStockpile`, `DDBDetectAllStockpiles`, `DDBGenerateContours`,
  `DDBMaskBorders`, `DDBComputeDeltaLocals`, `DDBApplyDelta`, `DDBApplyDeltaEx`: the cancellation steps 3 and 4). The README changelog
  of `Contract/` also describes the entry-path rule (every export that takes an entry path refuses an absolute path, a `..`
  segment, `.ddb` and invalid UTF-8 with `DDBERR_INVALIDARGS`), which changes no fixture. No other file changed.
* 2026-10-24: DroneDB `00b6768fcfd4738ea8d4b308b59db959289af875` (the pinned build): no file changes since `2c9508a`, SOURCE
  names the pinned commit.
* 2026-10-25: DroneDB `345cd5c2ef80ea6bd6ade3ab5f16a090d24d0193`: the artifact role `gsplat.georef` is gone from the `entry-types`
  fixture (the roles of `GaussianSplat` are `gsplat.lod`, `gsplat.spz`, `gsplat.bounds`); the contract files carry no planning
  identifiers any more, so `update-contract.sh` copies them verbatim.
* 2026-10-27: DroneDB `1bedffa8b723992a0ee4d889d664e91c92b0b228`: the `Model` roles in the `entry-types` fixture start with
  `model.bm3d` (`bm3d/model.bm3d`, `application/vnd.dronedb.bm3d`; the legacy `model.nexus` stays, listed only while
  `model.bm3d` is missing); `capabilities` lists `DDBBuildEx`; `build-artifacts.schema.json` allows `fallbackFor` on an
  artifact (`BuildArtifact.FallbackFor`). No other fixture changed (none lists a legacy artifact).
* 2026-10-28: DroneDB `c75d5442e97f258980adcfb141e604db31cfd866`: `resolve-build-file` is the object `{"path", "mediaType"}`
  (`build-file.schema.json` is an object schema; `ParseResolvedBuildFile` reads both shapes); `entry-types` lists the role
  `gsplat.export` of a Gaussian splat (`ArtifactRoles.GsplatExport`, the `.spz` made on demand); `capabilities` lists
  `DDBExportSplatSpz` and `DDBExportSplatTrainingData` in `symbols` and in `cancellable`; `entry.schema.json` describes
  the `georeferenced` and `georef` properties of a splat or model. The two exports are `IDdbWrapper` and `IDDB` members
  (`FakeDdbWrapper` records no fixture for them: a test configures them on a `Mock<FakeDdbWrapper>`).
* 2026-10-28: DroneDB `78a1518b01efffdcce9ab3162df269f6b1bbdcaf` (the pinned build): only the `Contract/README.md` text of
  `DDBExportSplatTrainingData` changed since `c75d5442` (`maxPoints` is at most 10000000, the bound the training data export
  of Registry already refuses above; `outFolder` must be missing or empty and outside of the dataset, else
  `DDBERR_INVALIDARGS`, which the task's own folder is). No fixture, schema or vector changed.
* 2026-10-28: DroneDB `8235fae7b4ddbf265e235de23aea7e0dd5fd047e`: `pending-build-info` gains `awaitingFiles` (boolean,
  required in the schema; `true` in the fixture of the deferred `roads.shp`): the build waits for files it lists in
  `missingDependencies`, so no timer retries it and `DDBIsBuildPending` does not count it; adding or moving in a file
  of one of those names makes it due at once (`awaitingFiles` false, `lastAttempt` 0). `PendingBuildInfo.AwaitingFiles`
  reads it (absent from an older libddb: false) and `FakeDdbWrapper.IsBuildPending` counts only the entries that do not
  await files. No other fixture, schema or vector changed.
* 2026-10-28: DroneDB `11c85d9c28051127b248841396de85ffa0c903b0`: the build object (`build-artifacts`,
  `build-artifacts-pending`, `list-entries-ex`) gains `awaitingFiles` (boolean, required in the schema; `true` in the
  fixture of the deferred `roads.shp`, `false` in the others), the value `pending-build-info` reports for the same
  marker. `EntryBuild.AwaitingFiles` reads it (absent from an older libddb: false) and the entry listing passes it to
  clients as `buildAwaitingFiles` next to `buildMissingDependencies`. No other fixture, schema or vector changed.
* 2026-10-28: DroneDB `a9f5e437ca3ad809442ce0d0bdccedec82a4b2a5`: an artifact of the build object (`build-artifacts`,
  `list-entries-ex`) and of `copy-build-artifacts` gains `version` (string, required in the schema), and
  `resolve-build-file` gains `version` (the version of the artifact the file belongs to; the tiles of a directory have the
  one of its index): it changes whenever a build rewrites or replaces the file a client opens under the same hash. The
  fixtures normalise it to `"<volatile>"`. `BuildArtifact.Version` and `ResolvedBuildFile.Version` read it (absent from an
  older libddb: null, and the URLs of the artifact stay unversioned). No other fixture, schema or vector changed.

* 2026-10-30: DroneDB `f878cef9e5b6f2762680c43e0838072f2cb8acb6`: the `entry-paths` vectors gain the spellings a file
  system opens as the `.ddb` folder, all `reserved` now: another letter case (`.DDB`), trailing dots and spaces
  (`.ddb.`, `.ddb `), an NTFS stream (`.ddb::$INDEX_ALLOCATION`) and the NTFS short name (`DDB~1`, any number).
  `EntryPathRule` follows `isReservedSegment`, and `DatasetPathPolicy` takes the rule from libddb as before. New
  fixtures `gdal-util-probe` (with its schema; the response of the helper program, which Registry does not read) and
  `info-pointcloud-no-footprint`; `entry.schema.json` describes the `warning` property, which the entry properties
  carry as they are. No adapter change.
* 2026-11-10: DroneDB `55ac29b9b63beb45bb91d91c08a0fc2df2db0223` (the DroneDB v2.4.0 release, the pinned build, libddb ABI 2.4: the first libddb
  2.x after 2.0.1 and the only one the Registry runs; the intermediate 2.1, 2.2 and 2.3 builds are not supported). Since
  `f878cef`: `capabilities` has `abi.minor` 4 and lists in `symbols` (the cancellable ones in `cancellable`) the
  exports with an `overwrite` option (`DDBAlignRasterEx`, `DDBMaskBordersEx`, `DDBMergeMultispectralEx`), the raster
  value exports that take `DDBRasterOptions` (`DDBGetRasterValueInfoEx`, `DDBGetRasterPointValueEx`,
  `DDBGetRasterPointValuePixelEx`, `DDBGetRasterAreaStatsEx`, `DDBGetRasterAreaStatsPixelEx`, `DDBGetRasterProfileEx`,
  `DDBGenerateContoursEx`, `DDBGenerateMemoryThumbnailEx2`, `DDBMemoryTileEx2`, `DDBExportRaster3`), the build with
  progress `DDBBuildEx2` (FR-PRC-42) and the contours with progress `DDBGenerateContoursEx2` (U-413); the build object
  (`build-artifacts`, `build-artifacts-pending`, `list-entries-ex`), `pending-build-info` and `copy-build-artifacts`
  gain `key`, the build key (required in the schemas; null in the build object of an entry that is not buildable),
  which `EntryBuild.Key`, `PendingBuildInfo.Key` and `CopiedBuildArtifacts.Key` read (U-210); the
  `raster-metadata-formula` histogram bins the range a viewer shows and gains `below` and `above` (additive); each item
  of the `algorithms` of `raster-metadata` gains `requiredBands` and `category` (required in the schema, U-415) and the
  list has `FAHRENHEIT` (U-202); `raster-info.schema.json` describes `detectedSensorName` (U-415) and
  `entry.schema.json` the `warningCode` property (U-408), which the Registry passes through as libddb writes them;
  `Contract/README.md` describes the changes of 2.4.0. `DDBRasterOptions.rescaleUnit` (U-202) is a field of the
  struct, not of a fixture: `NativeRasterOptions` is 64 bytes. No vector changed. `DdbAbi.Minor` is 4 and every export
  the Registry calls is declared in `NativeDdb`, so the startup check requires it (`DdbAbi.RequiredSymbols`); no
  export is optional and no code path depends on the ABI minor.
* 2026-11-11: DroneDB `cbc4bffb2e8efcad5d53ae8d6fb55a19213d682b` (the DroneDB v2.4.1 release, the pinned build, libddb
  ABI 2.4 unchanged: `DdbAbi.Minor` stays 4). Since `55ac29b`: only `Contract/README.md` changed, with a 2.4.1 entry (the
  area statistics and the thermal fallbacks read the raster in windows, so a large raster no longer exhausts the
  memory; the raw thermal data of a GDAL raster of more than 4 megapixels is refused). No export, schema, fixture or
  vector changed and no adapter change.
* 2026-11-14: DroneDB `8950c1f4624da12869b981d948f75e46b53efa77` (the DroneDB v2.6.0 release, the pinned build, libddb
  ABI 2.6: `DdbAbi.Minor` is 6). `capabilities` has `abi.minor` 6 and the exports of ABI 2.5: `DDBMemoryTileEx3`, which Registry calls for every
  tiles-ex tile (`NativeDdbWrapper.GenerateMemoryTileEx`, encoded once by libddb in the format of the tile URL) instead
  of `DDBMemoryTileEx` and `DDBMemoryTileEx2`, and `DDBRenderRasterRegionEx2` and `DDBRenderRasterIndexEx`, which it
  calls for every render (`RenderRasterRegion`, `RenderRasterIndex` and their `Pixels` forms) instead of
  `DDBRenderRasterRegionEx` and `DDBRenderRasterIndex`; it no longer declares the four exports it replaced. `effective-config` has
  `artefactCacheMb` (integer, the bound in MiB of libddb's artefact cache, 0 for none), which the Registry sends as
  `Ddb:ArtefactCacheMb` and reads back in `DdbEffectiveConfig.ArtefactCacheMb`; `Contract/README.md` has the 2.5.0 and
  2.6.0 entries. No other fixture, schema or vector changed.
* 2026-11-16: DroneDB `00bcd2d2c009735f85e7e4d8b2892dd350095e2b` (the DroneDB v2.7.2 release, the pinned build, libddb
  ABI 2.7, no export added or removed: `DdbAbi.Minor` stays 6, the lowest ABI the Registry needs). `capabilities` has
  `abi.minor` 7; `Contract/README.md` has the 2.7.0 entry (raster reads and renders through ddb-tilers, the operations
  on users' rasters in the raster helper, PDAL no longer linked) and the 2.7.1 entry (the exported and region GeoTIFFs
  have the metadata, scale and offset of their source again, a PixelIsPoint raster is exported where it is, the index
  render as a TIFF, the "PDAL" error of an unreadable point cloud) and the 2.7.2 entry (palette and masked rasters
  exported, built and rendered with the colour table, mask and overviews 2.6.0 gave them). No other fixture, schema
  or vector changed and no adapter change.
* 2026-11-18: DroneDB `0eff9316cbd02061df0199fd92493be5f168e674` (the DroneDB v2.8.0 release, the pinned build, libddb
  ABI 2.8, no export added or removed: `DdbAbi.Minor` stays 6, the lowest ABI the Registry needs). `capabilities` has
  `abi.minor` 8. The `pointcloud.copc` artifact gains `crs` (`{name, epsg, transformed}`: the CRS of the COPC, which
  the build chooses for a geographic or geocentric cloud), in `build-artifacts.schema.json` and the new fixture
  `build-artifacts-pointcloud` (cloud.las built), which `ArtifactCrs` reads (`FakeDdbWrapperTests` reads the fixture
  directly: the fake serves `build-artifacts`, where cloud.las is not built). Entry properties gain `crsStatus` of a
  point cloud and `hasMask` and the `noData` of each band of a GeoRaster (`add`, `list`, `list-entries`, `info-*`,
  `stac-*` and `gdal-util-probe` fixtures; `entry.schema.json`, `gdal-util-probe.schema.json`), and `warningCode`
  the build warnings `3dtiles-not-generated` and `textures-outside-dataset`; the Registry passes all of them through.
  `entry-types`: the `Vector` type has the sidecars `xsd` and `gfs`. `Contract/README.md` has the 2.8.0 entry. No
  vector changed and no adapter change.
* 2026-11-22: DroneDB `4154c08ab878ab42dedbbeefa1bbb820674173c1` (the DroneDB v2.8.1 release, the pinned build, libddb
  ABI 2.8, no export added or removed: `DdbAbi.Minor` stays 6). `Contract/README.md` has the 2.8.1 entry (ddb-tilers
  0.13.4: a point-cloud tile zoomed in past the density of the cloud draws a surface; Obj2Tiles v1.10.4: the 3D Tiles
  of an OBJ whose statements are indented with a tab, as ODM writes them). No fixture, schema or vector changed and no
  adapter change.
* 2026-11-22: DroneDB `9666bceb5139588bc31579276058d272fa97abc9` (the v2.9.0 release, libddb 2.9.0, ABI 2.9:
  `DdbAbi.Minor` 9, the adapter calls `DDBRescanEx2` for every rescan and no longer imports `DDBRescan` and
  `DDBRescanEx`). `capabilities` has `abi.minor` 9 and `DDBRescanEx2` in `symbols`; `Contract/README.md` has the 2.9.0
  entry. No other fixture, schema or vector changed.
* 2026-11-22: DroneDB `5d4c0bb13eadf948d5ac47a9c1af0cc601177779` (libddb 2.10.0, ABI 2.10, not yet released:
  `DdbAbi.Minor` 10, the adapter imports `DDBFindCoverage`, the images whose footprint intersects a geometry).
  `capabilities` has `abi.minor` 10 and `DDBFindCoverage` in `symbols`; `Contract/README.md` has the 2.10.0 entry. No
  other fixture, schema or vector changed.
* 2026-11-22: DroneDB `3c5d3ecfc0aa86662857f20f2dde38f7f452e20e` (libddb 2.10.0, not yet released): only the 2.10.0
  entry of `Contract/README.md` changed, which now lists a geometry spanning more than 180 degrees of longitude, or one
  that cannot be projected, among the `DDBERR_INVALIDARGS` refusals of `DDBFindCoverage`. No fixture, schema or vector
  changed.
* 2026-11-23: DroneDB `06ca124d75b81169601bb2fd1b99988751156e69` (the v2.10.0 release, libddb 2.10.0, ABI 2.10, the
  pinned build). `info-pointcloud-no-footprint`: the `warning` of a point cloud in a local CRS says that the CRS is
  local (`footprint unavailable: the file's coordinate system ("Site grid") is a local one, with no position on the
  earth`); the 2.10.0 entry of `Contract/README.md` says so. Same field and type, no adapter change; no other fixture,
  schema or vector changed.
* 2026-11-24: DroneDB `d6b8ce932f500bc4825f535413c1b9b14094555a` (libddb 2.11.0, ABI 2.11, not yet released:
  `DdbAbi.Minor` 11, the adapter imports `DDBBuildRasterStatistics`, the statistics of a built COG written next to it,
  and `BuildArtifact.Statistics` reads the `statistics` member of the `raster.cog` artifact). `capabilities` has
  `abi.minor` 11 and `DDBBuildRasterStatistics` in `symbols` and `cancellable`; `raster-info` has the `algorithms`,
  `colormaps` and `autoBands` of `raster-metadata` (its schema requires them); `raster-metadata` has the correctly
  rounded means of the exact sums; `build-artifacts` and `list-entries-ex` have `"statistics"` on the `raster.cog`
  artifact (`build-artifacts.schema.json`); `Contract/README.md` has the 2.11.0 entry. No other fixture, schema or
  vector changed.
* 2026-11-24: DroneDB `7b98c904670f93ede6b081b8b8f98575038d287b` (the v2.11.0 release, libddb 2.11.0, ABI 2.11, the
  pinned build): vendor/ddb-tilers at its release v0.14.0. No fixture, schema or vector changed.
* 2026-12-02: DroneDB `dcc0b0aaa39debf8b2431d6ce78bab88ba88218b` (the v2.14.0 release, libddb 2.14.0, ABI 2.14, the
  pinned build; it has the changes of 2.13.3 and 2.13.4, which the Registry did not pin): `capabilities` has
  `abi.minor` 14 with the same `symbols`; `entry.schema.json` has the optional photo properties `cameraRollAxis`,
  `bandName` and `centralWavelength`; `get-drone-image`, `info-drone-image` and the STAC fixtures have the new
  footprint (the ground the four corners of the image see) and orientation, and the extent of a dataset has the point
  of an entry that has no footprint; `Contract/README.md` has the 2.13.3, 2.13.4 and 2.14.0 entries (the 3D Tiles of
  models are built by Obj2Tiles v1.12.0). No vector changed.
* 2026-12-07: DroneDB `83623dc0da5a59f5ef84d98daded03c0529c5656` (the v2.16.0 release, libddb 2.16.0, ABI 2.16, the
  pinned build): `capabilities` has `abi.minor` 16 and lists `DDBRescan`, `DDBRescanEx` and `DDBRescanEx2` as
  cancellable, with the same `symbols`; `Contract/README.md` has the 2.16.0 entries (the statistics of a raster count
  only the pixels it shows fully opaque, statistics files of an earlier version are counted again without a build, and
  the rescans stop on a cancel). No schema or vector changed.
* 2026-12-02: DroneDB `55d8852cf0f15eac63b828d896e8cd7e255711ee` (the v2.15.1 release, libddb 2.15.1, ABI 2.15, the
  pinned build): `Contract/README.md` has the 2.15.1 entry (Obj2Tiles' libktx is in the folder `obj2tiles-ktx` next
  to Obj2Tiles, which libddb passes with `--ktx-path`). No fixture, schema or vector changed.
* 2026-12-02: DroneDB `f165c1de73e4c7a79f224695c3937d494f6f9dfe` (the v2.15.0 release, libddb 2.15.0, ABI 2.15, the
  pinned build; it has the changes of 2.14.0): `capabilities` has `abi.minor` 15 with the same `symbols`;
  `Contract/README.md` has the 2.15.0 entry (a model build reports the phase `model` with a fraction that never goes
  down; the bm3d files are built by bm3d 1.4.0). No other fixture, schema or vector changed.
* 2026-11-29: DroneDB `f725f51553a6875648d168b538daf8998ee9068c` (the v2.13.2 release, libddb 2.13.2, ABI 2.13, the
  pinned build): `Contract/README.md` has the 2.13.2 entry (a tag can be a Hub address, also of a folder; the 3D Tiles
  of models are built by Obj2Tiles v1.11.0). No fixture, schema or vector changed.
* 2026-11-25: DroneDB `050bd97278ff5222fa17cae23130c75f9782a16c` (the v2.13.1 release, libddb 2.13.1, ABI 2.13, the
  pinned build): `Contract/README.md` has the 2.13.1 entry (the `temp` kind of `DDBCleanupCache` also counts the
  temporary COGs earlier versions left). No fixture, schema or vector changed.
* 2026-11-25: DroneDB `13e8ff1d68c3115b1955e84652d11ffe17085e7c` (the v2.13.0 release, libddb 2.13.0, ABI 2.13, the
  pinned build): `capabilities` has `abi.minor` 13 and `DDBCleanupCache` in `symbols` and `cancellable`; the new
  `cache-cleanup` fixture and `cache-cleanup.schema.json` record `DDBCleanupCache`; `effective-config.schema.json`
  describes `artefactCacheMb` as a setting without effect (default 0); `Contract/README.md` has the 2.13.0 entry. No
  other fixture, schema or vector changed.
* 2026-11-24: DroneDB `5b2b8b9fae9c07c790eeb0bfd01297081f94bc34` (the v2.12.0 release, libddb 2.12.0, ABI 2.12, the
  pinned build): `capabilities` has `abi.minor` 12 and `DDBGetRasterValueInfoEx2` in `symbols` and `cancellable`;
  `build-artifacts` and `list-entries-ex` have `"sourceStatistics"` on the `raster.cog` artifact
  (`build-artifacts.schema.json`); `Contract/README.md` has the 2.12.0 entry. No other fixture, schema or vector
  changed.
* 2026-12-15: DroneDB `cc0892c4cc8e1bd84f84ca3ec07f44dff6dc145c` (libddb 2.17.0, ABI 2.17): `capabilities` has `abi.minor` 17,
  `DDBClipPointCloud` in `symbols` and `cancellable`, and `outputTooLarge` in `errorReasons`; `invalidContent` (reason
  of 2.16.2) was missing from the fixture and is listed now; `Contract/README.md` has the 2.16.1 to 2.17.0 entries.
  `FakeDdbWrapper.ClipPointCloud` records no fixture (a test configures it on a `Mock<FakeDdbWrapper>`). No other
  fixture, schema or vector changed.
* 2026-12-16: DroneDB `0f031727dfc0b7c1d57456e0ee779f7b551707a7` (the v2.18.0 release, libddb 2.18.0, ABI 2.18, the
  pinned build): `capabilities` has `abi.minor` 18 with the same `symbols`; `entry-types` lists the role `vector.dxf`
  (the DXF that the build of a DWG keeps); `entry.schema.json` has the optional `georefSource` of models and Gaussian
  splats (the dataset path of the sidecar that placed them, such as the `metadata.xml` of a model exported in blocks);
  `Contract/README.md` has the 2.18.0 entry (CAD drawings: the lon/lat rule, `vector.is3d`,
  `vector.crs.metresPerUnit`, `OGR_STYLE`; the `metadata.xml` sidecar and `georefSource`). No other fixture or vector
  changed.
* 2026-12-18: DroneDB `675cb0fa9f122e735aa46e502f5bb320f6f70b7c` (the v2.18.1 release, libddb 2.18.1, ABI 2.18, the
  pinned build): `Contract/README.md` has the 2.18.1 entry (the bm3d files of models are built by bm3d 1.5.0, which
  builds a model with a texture of more than 2 GiB of pixels and refuses a side longer than 65536 pixels). No fixture,
  schema or vector changed.
* 2026-12-19: DroneDB `8c1bc2c48d71278eaac8e564d7e552889a179656` (the v2.19.0 release, libddb 2.19.0, ABI 2.19, the
  pinned build): `capabilities` has `abi.minor` 19 with the same `symbols`; the description of `warningCode` in
  `entry.schema.json` names `xmp-damaged` and `metadata-unreadable`; `Contract/README.md` has the 2.19.0 entry (photos
  with damaged or unreadable metadata). No other fixture or vector changed.
* 2026-12-21: DroneDB `ed45a77f5665b4480c439a7da6f3a872b19d3703` (the v2.20.0 release, libddb 2.20.0, ABI 2.20, the
  pinned build): `capabilities` has `abi.minor` 20 with the same `symbols`; `Contract/README.md` has the 2.20.0 entry
  (models read without loading them, the glTF conversion in gdal-util, levels of detail of one size from Obj2Tiles
  1.13.0, bm3d 1.5.1). No other fixture or vector changed.
* 2026-12-21: DroneDB `ae04a2f9b2e14f5be75ea64aab1ca76f9c39e376` (the v2.21.0 release, libddb 2.21.0, ABI 2.21, the
  pinned build): `capabilities` has `abi.minor` 21 and `DDBPreviewRasterCrs`, `DDBSuggestRasterCrs` and `DDBSetRasterCrs`
  in `symbols` and `cancellable`; the schemas `preview-raster-crs`, `suggest-raster-crs` and `set-raster-crs` and their
  fixtures (two each) are new; `Contract/README.md` has the 2.20.1 and 2.21.0 entries (the coordinate system of
  rasters). No other fixture or vector changed.
* 2026-12-30: DroneDB `a85b0b888290dad1a9c45754ef88a441dfea8240` (the v2.22.0 release, libddb 2.22.0, ABI 2.22, the
  pinned build): `capabilities` has `abi.minor` 22 with the same `symbols`; `entry-types` gives `Video` and `GeoVideo`
  `thumbnail: "file"` and the sidecar `srt`, and makes `GeoVideo` buildable with the role `video.track`; `info-geovideo`,
  `video-track` and `video-track.schema.json` are new (the fake serves neither); `entry.schema.json` has the video
  properties, `gdal-util-probe.schema.json` the video probe; `Contract/README.md` has the 2.22.0 entry. No other fixture
  or vector changed.
