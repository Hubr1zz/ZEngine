# Third-party notices

ZEngine is licensed under the Apache License 2.0 (`LICENSE`). The files below contain or are derived from other projects
and stay under their own licenses.

| Project | Used in | License |
|---|---|---|
| [XeGTAO](https://github.com/GameTechDev/XeGTAO) | `src/ZEngine.Render/Shaders/ssao_gtao.wgsl` (port) | MIT, text in the file |
| [SMAA](https://github.com/iryoku/smaa) | `src/ZEngine.Render/Shaders/smaa_*.wgsl` (port) and its lookup textures | MIT, text in `smaa_common.wgsl` |
| [webgpu-headers](https://github.com/webgpu-native/webgpu-headers) | `src/ZEngine.WebGPU/include/webgpu.h` and the bindings generated from it | BSD-3-Clause, below |
| [wgpu-native](https://github.com/gfx-rs/wgpu-native) | `src/ZEngine.WebGPU/include/wgpu.h` and the bindings generated from it; the DLL is downloaded by `tools/gen-webgpu.ps1` | MIT or Apache-2.0, below |
| [miniaudio](https://github.com/mackron/miniaudio) | downloaded and compiled by `tools/build-audio.ps1` | public domain or MIT-0, `src/ZEngine.Audio/c/miniaudio-LICENSE.txt` |

NuGet packages are restored at build time and are not part of this repository: ppy.SDL3-CS, ppy.SDL3_ttf-CS,
SharpGLTF.Core, JoltPhysicsSharp, Hexa.NET.ImGui, Hexa.NET.ImGuizmo (MIT), StbImageSharp (Unlicense or MIT), and the
Microsoft and xUnit packages used for building and testing. The native libraries inside them (SDL3, SDL3_ttf with
FreeType and HarfBuzz, Jolt Physics, Dear ImGui) have licenses of their own. If you ship a game, include the notices of
everything you distribute.

## webgpu-headers

```
BSD 3-Clause License

Copyright (c) 2019, "WebGPU native" developers
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

```

## wgpu-native

```
MIT License

Copyright (c) 2021 The gfx-rs developers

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
