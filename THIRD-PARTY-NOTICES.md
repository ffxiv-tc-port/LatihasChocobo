# Third-party notices

This repository (LatihasChocobo, ffxiv-tc-port fork) includes material from the projects listed below.
Each entry gives the source, the exact commit the material was taken from, and the license text
that applies to that material.

## Saucy

- Source: https://github.com/PunishXIV/Saucy
- Taken from commit: `a7681826b9f0868e4169c5a966344b5a6d41427f` (2026-12-16), file `Saucy/Games/ChocoboRacing/ChocoboRaceDriver.cs`.
- What was taken: the approach of hooking the race chocobo director's `HandleInput`, and the command
  values (accelerate 10/11, turn left 12/13, turn right 14/15, jump 16), which are now used to recognise
  the layout of `HandleInput` (the plugin answers its input queries instead of sending commands itself).
  The code was rewritten; `RaceDirectDrive.cs` says so in a header comment
  that points back to this notice.
- Also taken from commit `27492e230808683fbc104e87e1c5e0b5b1191a57` (2026-12-16; the route files were last
  changed in `6ec2064262e0ec5e49786a93638eb90dcf1c59e5`), files `Saucy/Games/ChocoboRacing/Routes/389_0.json`
  through `391_6.json` (23 lane routes for the three race tracks). Saucy's `ChocoboRaceTrack.cs` states that
  the lane routes come from Chocoholic by kawaii. They are converted (every second point, 5 cm grid) into
  `Resources/ChocoboRoutes.bin`, which is embedded in the plugin; `RaceRoutes.cs` reads it. The start-area
  no-steer circles in `RaceRoutes.cs` are Saucy's `NoSteerAreas` values. The lane-choice idea (shortest lane
  over the next 40 yalms, change only when clearly shorter) follows Saucy's driver; the code was rewritten.

```
BSD 3-Clause License

Copyright (c) 2023, Puni.sh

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

## FFXIVClientStructs

- Source: https://github.com/aers/FFXIVClientStructs
- Taken from commit: `73240fd5221e17a5a239b2ded06562de0678329a` (2026-11-10), file
  `FFXIVClientStructs/FFXIV/Client/Game/GoldSaucer/RaceChocoboDirector.cs`.
- What was taken: the call-site signature used to locate `RaceChocoboDirector.HandleInput`.

```
MIT License

Copyright (c) 2021-2023 aers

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
