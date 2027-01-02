# Third-party notices

## In the program

Scarlett Host is one file that carries what it runs on:

- **.NET 9 runtime and Windows Forms** (`Microsoft.NETCore.App`, `Microsoft.WindowsDesktop.App`), and
  **System.Security.Cryptography.ProtectedData**. Copyright (c) .NET Foundation and Contributors. MIT License, below. The
  runtime holds parts with licences of their own: see
  [dotnet/runtime](https://github.com/dotnet/runtime/blob/release/9.0/THIRD-PARTY-NOTICES.TXT) and
  [dotnet/winforms](https://github.com/dotnet/winforms/blob/release/9.0/THIRD-PARTY-NOTICES.TXT).

> The MIT License (MIT)
>
> Copyright (c) .NET Foundation and Contributors
>
> All rights reserved.
>
> Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation
> files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy,
> modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the
> Software is furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
> Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
> WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
> COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE,
> ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## Not in the program

Each is a program of its own, with its own licence. None of their code is here.

| Program | Licence | How it gets here |
|---|---|---|
| [Sunshine](https://github.com/SunshineStream/Sunshine) | GPL-3.0 | downloaded from its own release on GitHub and installed when you choose **Set up** |
| [Moonlight](https://github.com/moonlight-stream/moonlight-qt) | GPL-3.0 | on the handheld: Scarlett downloads it from its own release |
| [ViGEmBus](https://github.com/nefarius/ViGEmBus) | BSD-3-Clause | downloaded from its own release on GitHub and installed with Sunshine when you choose **Set up**, or when you choose **Install** beside Controller, unless it is here already |
| [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) | MIT | downloaded from its own release on GitHub and installed with Sunshine when you choose **Set up**, or when you choose **Install** beside Display, unless it is here already |

The pairing follows CPace (the draft of the IRTF's Crypto Forum Research Group) and RFC 9380, written for Scarlett.
