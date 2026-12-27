# Third-party notices

Anchorbase includes parts of the work below.

## Phosphor Icons

The icons in the studio, on the website and in the VS Code extension. https://phosphoricons.com

```
MIT License

Copyright (c) 2023 Phosphor Icons

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Mona Sans and Geist Mono

The typefaces on the website and in the studio, kept in `src/Anchorbase.Api/wwwroot/fonts`. Both are under the SIL Open
Font License 1.1; the full text is next to each font.

- Mona Sans, copyright 2022 The Mona Sans Project Authors (https://github.com/github/mona-sans):
  [mona-sans-OFL.txt](src/Anchorbase.Api/wwwroot/fonts/mona-sans-OFL.txt)
- Geist Mono, copyright 2024 The Geist Project Authors (https://github.com/vercel/geist-font):
  [geist-mono-OFL.txt](src/Anchorbase.Api/wwwroot/fonts/geist-mono-OFL.txt)

## SkiaSharp (image transformations)

Images are resized on download with SkiaSharp (https://github.com/mono/SkiaSharp, MIT, copyright .NET Foundation and
Contributors), a NuGet package. Its native library is built from Skia (BSD-3-Clause, copyright Google LLC) and the
image libraries Skia uses (libjpeg-turbo, libpng, libwebp, zlib, among others). Their notices are in
`THIRD-PARTY-NOTICES.txt` in the SkiaSharp native-asset NuGet packages.

## sucrase (TypeScript for edge functions)

`src/Anchorbase.Api/Functions/Vendor/sucrase.min.js` strips TypeScript types from edge functions. It is a single-file
build (made with esbuild) of these packages:

| Package | Version | License |
|---|---|---|
| sucrase | 3.35.1 | MIT |
| lines-and-columns | 1.2.4 | MIT |
| ts-interface-checker | 0.1.13 | Apache-2.0 |
| @jridgewell/gen-mapping | 0.3.13 | MIT |
| @jridgewell/resolve-uri | 3.1.3 | MIT |
| @jridgewell/sourcemap-codec | 1.6.0 | MIT |
| @jridgewell/trace-mapping | 0.3.31 | MIT |

sucrase's license is in `src/Anchorbase.Api/Functions/Vendor/sucrase.LICENSE`. The MIT and Apache-2.0 licenses permit
use in AGPL-3.0 software; the Apache-2.0 license text is at https://www.apache.org/licenses/LICENSE-2.0.

To rebuild it:

```sh
npm install sucrase@3.35.1 esbuild
echo 'import { transform } from "sucrase";
globalThis.AnchorbaseTs = { transform: (code) => transform(code, { transforms: ["typescript"], disableESTransforms: true }).code };' > entry.js
npx esbuild entry.js --bundle --format=iife --platform=neutral --main-fields=module,main --target=es2020 --minify --legal-comments=eof --outfile=sucrase.min.js
```
