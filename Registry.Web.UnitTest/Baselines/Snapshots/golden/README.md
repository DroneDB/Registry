# Golden JSON contract tests

One file per case of `Baselines/GoldenJsonTests.cs`: the answer of a JSON
endpoint the Hub calls (`Registry.Web/ClientApp/webapp/js/libs/ddb/*.js`), requested through
`RegistryWebFactory` (the real pipeline, SQLite, `FakeDdbWrapper` over the DroneDB contract
fixtures, `TestAuthHandler` identities).

These goldens are the safety net of the wire format (ProblemDetails errors, System.Text.Json).
**Any difference must be on purpose.** The entries of `ds-list-root` and `ds-search` carry `artifacts` (the built `ortho.tif`: its `raster.cog` link), additive. `sys-features` has `entryTypes` (libddb's `DDBGetEntryTypes`, passed through) and `archiveExtensions` (the extractor's rule) for the Hub, additive: no existing member changed. The datasets (`orgs-datasets*`, `ds-ex`) carry `busy`: null, or the task that imports the dataset or rescans its index (`kind`, `taskId`, `progress`), additive; `error-409-dataset-busy` is the refusal of a busy dataset (members `datasetBusy` and `taskId`), and its import task, seeded in the write organization, is the item of `sys-tasks` and the dataset counted by `orgs-list-admin` and `users-detailed`. Update on purpose, then review the diff:

```
REGISTRY_UPDATE_SNAPSHOTS=1 dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~GoldenJsonTests"
```

A failing case prints an ordered line diff (`- golden`, `+ now`, `@@ line N` of the new file).

## File format

```json
{
  "request": "GET /sys/features",          // method and path as sent (no host)
  "caller": "anonymous",                    // anonymous | user (no membership) | organization owner | organization owner (write org) | admin
  "status": 200,
  "contentType": "application/json; charset=utf-8",   // null when the response has none
  "headers": { "X-Total-Count": "1" },      // only the contract headers, only when present
  "bodyKind": "json",                       // json | text | empty
  "body": { }                               // the scrubbed body
}
```

* Object keys keep the order and casing the server wrote: both are part of the wire format.
* Numbers are kept as written (`1.0` stays `1.0`, `100` stays `100`).
* String escaping is normalised (the file writes non-ASCII and `<>&'` as is): only the JSON value is
  compared, not how the serializer escaped it.
* `bodyKind` tells a JSON string body (`"1.2.3"`) from a plain-text one (`1.2.3`).
* Every case declares its status: a 5xx is never recorded, even in update mode.

## Scrubbed values (`JsonScrubber`, one helper for every case)

| What | Rule | Placeholder | Type kept |
|---|---|---|---|
| `token` (any casing) | property | `"<token>"` | string |
| `expires` (any casing): token expiry, epoch seconds = now + `TokenExpirationInDays` | property | `0` | number |
| `instanceHash` (any casing): the hash of the instance id, random per host | property | `"<instance-hash>"` | string |
| `registryVersion`, `hubVersion`, `ddbVersion` (any casing) | property | `"<version>"` (also when the value is null: `HubInfo` is process-wide, so null or a version depending on what ran before) | string |
| The Registry version (read from `GET /sys/version` at start), the fake libddb version (`FakeDdbWrapper.Version`), `HubInfo.CurrentVersion` | whole string value | `"<version>"` | string |
| The factory temp root (`/tmp/registry-web-factory/<id>`), in any string | substring | `<root>` | string |
| A JWT (`eyJ….….…`) | whole string value | `"<jwt>"` | string |
| An ISO 8601 date-time | whole string value | `"<datetime>"` (no offset), `"<datetime:Z>"` (UTC `Z`), `"<datetime:offset>"` (`±hh:mm`) | string |
| A GUID (user ids, meta ids, dataset internal references), in any string | substring | `<guid>` | string |

Date-times keep their offset form on purpose: how a serializer writes the `DateTimeKind` is part of
the wire format; the fraction digits are not (Json.NET trims trailing zeros).
Not scrubbed because they are stable: the fixture values (`mtime` 1700000000, hashes, sizes, meta
`mtime` 0), the TestServer host `http://localhost` and `ddb+unsafe://localhost`.

## Order

Arrays keep the server order, except where it is not part of the contract (sorted by the test,
ordinal):

* `users-list`, `users-detailed`: by `userName` (the identity store has no defined order).

`orgs-list`, `orgs-list-admin` and `orgs-public` are not sorted by the test: the server answers them by `name`, then `slug`
(the database's string order: upper case before lower case in SQLite).

Read-only cases share one host; a case that changes state (`orgs-create`, `orgs-datasets-create`,
`users-create`) runs on its own host, so no golden depends on the test order.

## libddb answers

From the DroneDB contract fixtures (`Registry.Adapters.Testing/Contract`), through
`FakeDdbWrapper`. The calls no fixture records are set up in the test (`GoldenDdb`) with the
shapes libddb returns:

* dataset root meta (`name`, `visibility`, `DDBMetaGet`/`DDBMetaSet` on path ""): a per-folder
  store, seeded for `golden-ds`; a missing key throws `DdbException` like libddb; text that is not
  JSON is stored as a JSON string (`MetaManager::validateData`);
* dataset root info (`DDBInfo` of the dataset folder, no hash): a `DroneDB` (7) entry with
  `properties.entries` / `properties.meta` (`Database::getProperties`) and the size of the
  contract dataset (`list` fixture), 0 for a created dataset;
* entry queries the fixtures do not record (`DDBListEntries`/`DDBListEntrySummaries`): the
  whole-dataset fixture filtered with libddb's `listEntries` rules (folder descendants, depth when
  not recursive, types, case-insensitive name glob, ordered by path); empty for a created dataset;
* `DDBGet` of an indexed path without a `get-*` fixture: its entry of the `list` fixture.

The fixtures are stateless: `meta-set`/`meta-unset` do not change a later read, and `meta-list`
(fixture) lists `name` and `tags` while the root store holds `name` and `visibility`.

## Cases

| Golden | Request | Caller | Status |
|---|---|---|---|
| sys-config | GET /sys/config | admin | 200 |
| sys-version | GET /sys/version | user | 200 |
| sys-features | GET /sys/features | anonymous | 200 |
| sys-processing-nodes | GET /sys/processingNodes | user | 200 |
| sys-tasks | GET /sys/tasks | admin | 200 |
| users-authenticate | POST /users/authenticate (form) | anonymous | 200 |
| users-authenticate-refresh | POST /users/authenticate/refresh | admin | 200 |
| users-list | GET /users | admin | 200 |
| users-detailed | GET /users/detailed | admin | 200 |
| users-roles | GET /users/roles | admin | 200 |
| users-me | GET /users/me | owner | 200 |
| users-storage | GET /users/storage | owner | 200 |
| users-user-storage | GET /users/{user}/storage | admin | 200 |
| users-user-orgs | GET /users/{user}/orgs | admin | 200 |
| users-create | POST /users (JSON) | admin | 200 |
| orgs-list | GET /orgs | owner | 200 |
| orgs-list-admin | GET /orgs | admin | 200 |
| orgs-create | POST /orgs (form) | owner | 201 |
| orgs-get | GET /orgs/{org}/ | owner | 200 |
| orgs-datasets | GET /orgs/{org}/ds | owner | 200 |
| orgs-datasets-paged | GET /orgs/{org}/ds?includeThumbnailCheck&skip&take&sort (`X-Total-Count`) | owner | 200 |
| orgs-import-sources | GET /orgs/{org}/import/sources | owner | 200 |
| orgs-datasets-create | POST /orgs/{org}/ds (form) | owner | 201 |
| ds-get | GET /orgs/{org}/ds/{ds} | owner | 200 |
| ds-list-root | POST /orgs/{org}/ds/{ds}/list | owner | 200 |
| ds-list-folder | POST /orgs/{org}/ds/{ds}/list path=sub | owner | 200 |
| ds-search | POST /orgs/{org}/ds/{ds}/search query=* | owner | 200 |
| ds-builds-pending | GET /orgs/{org}/ds/{ds}/builds/pending | owner | 200 |
| ds-ex, ds-stamp, ds-batches | GET /orgs/{org}/ds/{ds}/ex, …/stamp, …/batches (the other dataset answers that carry libddb values) | owner | 200 |
| ds-chattr | POST …/chattr attrs={"public":true} | owner | 200 |
| meta-dump | POST …/meta/dump | owner | 200 |
| share-init | POST /share/init tag=org/ds | owner | 200 |
| users-meta, users-user-meta | GET /users/meta, /users/{user}/meta | owner, admin | 200 |
| orgs-public | GET /orgs/public | anonymous | 200 |
| meta-list, meta-list-entry | GET …/meta/list[?path=sub/img.jpg] | owner | 200 |
| meta-get, meta-get-list | GET …/meta/get/annotation?path=sub/img.jpg, …/meta/get/tags | owner | 200 |
| meta-set, meta-unset | POST …/meta/set, …/meta/unset (form) | owner | 200 |
| tasks-tools, tasks-list | GET …/tasks/tools, …/tasks | owner | 200 |
| stac-collection, stac-item, stac-item-image | GET …/stac, …/stac/{base64("ortho.tif")}, …/stac/{base64("sub/img.jpg")} | owner | 200 |
| stac-api-landing, stac-api-collections | GET /stac, /stac/collections | owner | 200 |
| stac-api-collection, stac-api-items, stac-api-item | GET /stac/collections/{org}/{ds}[/items[/{base64url("ortho.tif")}]] | owner | 200 |
| stac-api-search | GET /stac/search?collections={org}/{ds} | owner | 200 |
| ogcapi-landing, ogcapi-conformance, ogcapi-collections | GET …/ogcapi[/conformance\|/collections]?f=json | owner | 200 |

Error bodies: RFC 9457 `ProblemDetails`, `application/problem+json`
with `type`, `title`, `status`, `detail` (the message), `traceId` (scrubbed to `<trace-id>`) and the
`noRetry` extension member; a model-validation body is a `ValidationProblemDetails` (`errors` per
field, `detail` with the joined field messages). 401 only for anonymous callers.

| Golden | Request | Caller | Status | Body |
|---|---|---|---|---|
| error-400-invalid-slug | POST /orgs/{org}/ds slug="Not A Slug!" | owner | 400 | manager `BadRequestException` |
| error-400-model-validation | POST …/meta/remove without `id` | owner | 400 | model validation |
| error-429-login | POST /users/authenticate, the eleventh attempt of one address within a minute | anonymous | 429 | `SignInThrottle` (`TooManyRequestsException`), with `Retry-After` |
| error-401-anonymous-gate | GET /users/storage | anonymous | 401 | `[Authorize]` challenge: "Not signed in" (`RegistryAuthorizationResultHandler`) |
| error-401-anonymous-private-org | GET /orgs/{org}/ds | anonymous | 401 | manager `ForbiddenException`, anonymous caller |
| error-403-non-member | GET /orgs/{org}/ds/{ds} | user | 403 | manager `ForbiddenException`, authenticated caller |
| error-403-non-admin | GET /sys/config | user | 403 | Admin policy (`RegistryAuthorizationResultHandler`) |
| error-404-missing-dataset | GET /orgs/{org}/ds/golden-missing | owner | 404 | manager `NotFoundException` |
| error-404-missing-organization | GET /orgs/golden-nowhere/ | owner | 404 | manager `NotFoundException` |

The authorization middleware's 401 and 403 are written by `RegistryAuthorizationResultHandler` (FR-XC-29)
after the scheme's own challenge: production's JWT scheme adds `WWW-Authenticate: Bearer` (not recorded).

## Not covered (and why)

* `raster-info`, `raster-metadata`, `raster-value-info`, `raster-point-value`, `raster-area-stats`,
  `raster-profile`, `contours`, `stockpile/*`: they read a built COG on disk (404 "Processed data …
  not available yet" without one) and most libddb raster calls have no fixture.
* `ogcapi/collections/{id}/items` (the Hub's features call): needs the built `vec/source.gpkg` and
  `DDBQueryVector` has no fixture; Registry passes libddb's GeoJSON through, so a set-up value would
  only test the mock.
* `/orgs/{org}/members`: member management is disabled by default (500; the endpoint smoke test records it); the Hub calls it only when the feature is on.
* `POST …/tasks`, `GET …/tasks/{id}`, `…/log`, `…/retry`, `…/delete`, `/sys/tasks/{id}/delete`:
  they enqueue or need a Hangfire job; only the empty listings are recorded.
* Dataset writes (`obj` upload/delete/move/copy, `rename`, `transfer`, `build`, `rescan`, `chattr`,
  push, share): libddb mutations without fixtures (`DDBAdd` with hints, `DDBRemove`,
  `DDBMoveEntry`, …) and file-system side effects.
* `PUT`/`DELETE` of users, organizations and datasets: empty `200` bodies or file-system side
  effects; `/sys/processingNodes/{id}/*`: no node configured.
* Binary or non-JSON endpoints: downloads, thumbnails, tiles, MVT, `upload-probe`, OGC XML (WMS,
  WFS, WCS, WMTS).

## Observed today (recorded as is, not fixed here)

* `orgs-datasets-create` returns `permissions: null` and `hasThumbnail: null`.
* `ds-get` answers an array with one entry.
* `error-401-non-member`: an authenticated user without access gets 401.

## Fixed since recorded (goldens updated on purpose)

* `sys-features` / `sys-config`: `datasetThumbnailCandidates` (and `sys-config`'s
  `BlockedFileExtensions`) listed every item twice: the configuration binder appended the
  configured array to the settings' initializer array. Config-bound lists have no initializer now;
  their defaults apply when not set (`SettingsListBindingTests`). `sys-config`'s Thumbnails
  section is no longer active (its current values equal the defaults).
* `users-list`: users without a role had `"roles": [null]`, now `[]` like `users-detailed`
  (`UsersManagerTest.GetAll_UserWithoutRole_HasNoRoles`).
* `orgs-create` returned `owner` as the user id, now the user name like `orgs-get`/`orgs-list`
  (`OrganizationManagerTest.AddNew_AnswersTheOwnerLikeGetAndList`).
* `ogcapi-landing` / `ogcapi-collections`: a link without a title and a collection without a description had
  `"title": null` and `"description": null`, which are no strings; the members are left out now
  (`OgcApiErrorsHttpTests.TheLandingPage_HasNoNullMember`).

## Additions (goldens updated on purpose)

* `ds-stamp`: `datasetId`, the lowercase hex SHA-256 of the dataset's `InternalRef` (the golden dataset has a fixed one),
  additive: the same after a rename or a move, another after the dataset is deleted and created again; the push init
  answer has it too when the push is accepted (`DatasetIdTests`, `PushPipelineTests.Init_*`).
* `sys-config`: a `Smtp` section (outgoing e-mail, off by default). Its password is a sensitive field: only
  whether it is set is shown (`EmailEndpointTests.ConfigView_ShowsTheSmtpSection_WithoutThePassword`).
* `sys-features`: `emailEnabled`, whether the server sends e-mail (`AppSettings:Smtp:Enabled`), so clients can hide
  what needs e-mail (`EmailEndpointTests.Features_TellWhetherEmailIsEnabled_ToAnonymousClients`).
* `sys-config`: an `UpdateCheck` section (the daily update check): its description is the disclosure of what the check
  sends, with the instance id (`<guid>` here), and its fields are the cron, the e-mail mode, the instance id and the
  documentation link.
* `sys-features`: `updateCheckEnabled` (the cron is not disabled) and `instanceHash` (scrubbed: random per host).
* `sys-features`: `inputRules` (FR-XC-12: the slug, e-mail, entry name, "already exists", cron and Latin-letter rules,
  each with its ECMAScript pattern, limits and texts) and `systemRoles` (`admin`, `deactivated`), additive
  (`InputRulesTests`, `UserRolesHttpTests.Features_ListTheInputRules_AndBothSystemRoles`).
* `sys-features`: `inputRules.name` (FR-XC-12, D-007: the user and role name rule, `^[a-z0-9]{1,127}$`) and `inputRules.cron`
  `minFields` and `maxFields` (5 and 6), additive (`InputRulesTests.Name_*`, `InputRulesTests.Cron_TheDisableWords_AreCronSettings_InAnyCase`).
* `sys-features`: `rasterExportWindow` (FR-RAS-16, FR-XC-22: the libddb the Registry runs exports the window of a raster
  export; always `true` with libddb 2.4), additive (`RasterExportToolTests.TheRasterExportWindowFeature_IsAlwaysTrue`,
  `RasterExportWindowHttpTests`).
* `tasks-tools`: the `rescaleUnit` and `bbox` members of `raster-export` no longer say "Needs libddb 2.3 or later" (libddb
  2.4 is the only libddb the Registry runs); no member changed.
* `sys-config`: the Processing Platform section has `MaxArchiveEntries` (the most files an archive extracted into a
  dataset may have, at least 1), additive.
* `sys-config`: a cron field of the Cron Jobs section carries the schedule its job runs when it is empty as `defaultValue`
  (`JobScheduleOptions.DefaultCrons`, FR-ADM-13; it was `null`) (`ConfigurationCronDefaultsTests`).
* Organizations: `datasetCount` and `lastModified` (the newest write to the index of one of its datasets, its creation date when none can
  be read). Filled for the owner, administrators and members (`orgs-list`, `orgs-list-admin`, `orgs-get`; `orgs-create` has 0 and its
  creation date), `null` for the others (the shared public organization in `orgs-list`, `orgs-public`). Datasets: `lastModified` in
  `orgs-datasets`, `orgs-datasets-paged`, `orgs-datasets-create` and `ds-ex`; `null` here because the fake libddb has no index file
  (`OrganizationManagerTest`, `DatasetListQueryTests`).
* libddb 2.8 (the contract fixtures of DroneDB 2.8.0), passed through as libddb gives them: the entries of
  `ds-list-root`, `ds-search`, `stac-api-items` and `stac-api-search` have the `crsStatus` of the point cloud
  (`"projected"`), and those and `stac-item`, `stac-api-item` the `hasMask` of the GeoRaster (`false`); `sys-features`:
  the `Vector` entry type has the sidecars `xsd` and `gfs` (the schemas of a GML). Additive, no member changed.
* The tool `rescan-entries` (a rescan of selected entries, which does not lock the dataset): `sys-features` lists it among the tools and
  `tasks-tools` gives its input schema (`paths`, `stopOnError`). Additive, no member changed.
* Organizations: `logoUrl`, where the logo of the organization is (`/orgs/{slug}/logo?v={version}`), `null` when it has none
  (the case in every golden here: `orgs-list`, `orgs-list-admin`, `orgs-get`, `orgs-create`, `orgs-public`). Additive, no
  member changed (`OrganizationLogoHttpTests.TheLogoUrl_IsInEveryAnswerThatShowsTheOrganization`).
* Processing nodes that users add: `sys-features` has `userNodesEnabled` (whether the caller may use organization nodes and
  personal tokens), and `sys-config` documents the new `ProcessingPlatform` keys and the `RequiresUserToken`, `PresetId` and
  `MaxImages` fields of a `NodeOdx` entry (the description of `NodeOdx` names them). `sys-processing-nodes` is unchanged: the
  `/sys/processingNodes` routes still list the nodes that carry a server token, and only those. Additive, no member changed.
* The tools `pointcloud-clip-export` (a clip of a point cloud as a LAZ file to download) and `pointcloud-clip` (the clip saved
  as a file of the dataset): `sys-features` lists them among the tools and `tasks-tools` gives their input schemas (`keep`,
  `match`, `boxes`, and `fileName` or `output` and `overwrite`). The description of `MaxExportSizeBytes` in `sys-config` also names the
  clip download, which the limit applies to. `wire/dto-shapes.json` has the port types of the call to libddb (`ClipBox`,
  `PointCloudClipOptions`, `PointCloudClipResult`). Additive, no member changed.
* `sys-features`: `localProcessing` (`enabled`, `maxPhotos`, `maxPhotosWithoutGpu`: photogrammetry in the browser,
  `AppSettings:LocalProcessing`, off by default), additive (`LocalProcessingHttpTests` for what the switch serves).
