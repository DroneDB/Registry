# Notice

Copyright © 2020–2026 Digipa S.R.L.

DroneDB Registry and DroneDB Hub are licensed under the DroneDB Source-Available License 1.1 ([LICENSE.md](LICENSE.md)). Uses that the licence does not permit need a commercial licence: see [COMMERCIAL.md](COMMERCIAL.md).

## Earlier releases

Releases before 3.0.0 were published under earlier licence terms. Those terms still apply to those releases. Releases before 3.0.0 get no further fixes, including security fixes.

## Third-party components

The licence covers only the work of Digipa S.R.L. Each component below keeps its own licence. Nothing in the DroneDB Source-Available License or in a commercial licence agreement limits the rights that these licences give you.

### Linked into Registry

| Component | Licence | Note |
| --- | --- | --- |
| DroneDB library (libddb) | MPL-2.0 | Full source: <https://github.com/DroneDB/DroneDB> |
| Hangfire.Core, Hangfire.AspNetCore, Hangfire.NetCore, Hangfire.InMemory | LGPL-3.0 | Loaded as separate assemblies. You may replace or modify them and reverse engineer Registry to debug such modifications. |
| Hangfire.MySqlStorage | LGPL-3.0 | As above |
| GEOS (inside the DroneDB library, through GDAL) | LGPL-2.1 | The full source of the DroneDB library is public, so you can relink it with a modified GEOS. |
| Other NuGet packages | MIT, Apache-2.0, BSD-3-Clause, Microsoft .NET Library License | The list with licence texts is in [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md). |

The libraries inside the DroneDB library (GDAL, PROJ, PDAL and others) and their licence texts are listed in `/usr/share/doc/ddb/third-party` in the Docker image and in the DroneDB packages.

### Separate programs in the Docker image

The image also contains programs that Registry runs as separate processes. They are not part of Registry and are not licensed under the DroneDB Source-Available License:

| Program | Licence | Source |
| --- | --- | --- |
| `ddb` (DroneDB command line), `gdal-util` (sandboxed GDAL helper) | MPL-2.0 | <https://github.com/DroneDB/DroneDB>, <https://github.com/DroneDB/gdal-util> |
| `metadata-util` (image metadata helper, uses Exiv2) | GPL-2.0-or-later | The source archive of the metadata-util release that DroneDB pins: <https://github.com/DroneDB/metadata-util/releases> |
| `bm3d` (3D model builder, derived from Nexus, vcglib and corto) | GPL-3.0 | The source archive of the bm3d release that DroneDB pins: <https://github.com/DroneDB/bm3d/releases> |
| `Obj2Tiles` (3D Tiles builder) | AGPL-3.0 | <https://github.com/OpenDroneMap/Obj2Tiles> |
| `dwg2dxf` (LibreDWG, DWG to DXF converter) | GPL-3.0-or-later | <https://www.gnu.org/software/libredwg/> |
| `build-lod` (Gaussian splat levels of detail, from Spark) | MIT | <https://github.com/sparkjsdev/spark> |

Their licence texts are in `/usr/share/doc/ddb` in the image.

### In the web client (Hub)

| Component | Licence |
| --- | --- |
| WebSfM (photogrammetry in the browser, served at `/websfm/`) | MIT, with parts under their own licences (below) |
| Potree and its libraries | BSD-2-Clause and the licences in `potree/libs` |
| bm3d-viewer (3D model viewer) | MIT |
| Nexus web viewer (models built before bm3d) | MIT |
| DOMPurify | MPL-2.0 or Apache-2.0 |
| Font Awesome Free | CC-BY-4.0, OFL-1.1 and MIT |
| Inter font | OFL-1.1 |
| Other npm packages | MIT, ISC, BSD-2-Clause, BSD-3-Clause, Apache-2.0, Zlib, Python-2.0, CC0-1.0 |

### WebSfM

The Hub ships a build of WebSfM (<https://github.com/fdahle/websfm>), changed by DroneDB (<https://github.com/DroneDB/websfm>):

> MIT License
>
> Copyright (c) 2026 Felix Dahle
>
> Permission is hereby granted, free of charge, to any person obtaining a copy
> of this software and associated documentation files (the "Software"), to deal
> in the Software without restriction, including without limitation the rights
> to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
> copies of the Software, and to permit persons to whom the Software is
> furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all
> copies or substantial portions of the Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
> IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
> FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
> AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
> LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
> OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
> SOFTWARE.

The build also contains work of others. The full licence texts of these parts, and of the npm packages and Rust crates in the build, are in `websfm/THIRD_PARTY_NOTICES.txt` of the Hub and in the About window of WebSfM.

| Part | Copyright | Licence |
| --- | --- | --- |
| AprilTag tag36h11 codes | (C) 2013-2016 The Regents of The University of Michigan | BSD-2-Clause |
| ArUco dictionaries of OpenCV | The OpenCV authors | Apache-2.0 |
| Port of the radiometric model of MicaSense `imageprocessing` | (c) 2017 MicaSense, Inc. | MIT |
| Simulation constants of CSF, in the ground filter | Copyright 2017 State Key Laboratory of Remote Sensing Science, Institute of Remote Sensing Science and Engineering, Beijing Normal University | Apache-2.0 |
| Cut-off constant of MAGSAC++, in the match verifier | Daniel Barath, Czech Technical University | BSD-3-Clause |
| `poisson_reconstruction` crate, changed | Sébastien Crozet and Foresight Mining | MIT or Apache-2.0 |
| `rstar` crate | (c) 2018 The rstar project developers | MIT or Apache-2.0 |
| `wasm_sync` crate | Its authors (<https://github.com/DouglasDwyer/wasm_sync>) | Apache-2.0 |
| LERC | Copyright 2015-2026 Esri. An implementation of United States Patent 9,002,126, whose practice is granted by clause 3 of the Apache License 2.0 | Apache-2.0 |
| SQLite WebAssembly (`@sqlite.org/sqlite-wasm`) | The SQLite authors | Apache-2.0; SQLite itself is in the public domain |
| EPSG Geodetic Parameter Dataset | Owned by the International Association of Oil & Gas Producers (IOGP) | [EPSG Terms of Use](https://epsg.org/terms-of-use.html) |
| GeoNames place names | GeoNames (<https://www.geonames.org>) | CC-BY-4.0 |

The build contains no learned model weights.

## Trademarks

DroneDB is a trademark of Digipa S.R.L. (U.S. registration 6368406). Neither the licence nor this notice grants any right to use it.
