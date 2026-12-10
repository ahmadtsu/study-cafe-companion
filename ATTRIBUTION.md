# Attribution and Third-Party Notices

Study Cafe Companion incorporates architectural patterns, native Win32/UIA taskbar docking logic, and Windows 11 Fluent design token references adapted from open-source software under the MIT License.

---

### EverythingToolbar

- **Project:** [EverythingToolbar](https://github.com/srwi/EverythingToolbar)
- **Author:** Stephan Rumswinkel and contributors
- **License:** MIT License (Copyright © 2023 Stephan Rumswinkel)

Parts of the taskbar layout measurement (`TaskbarLayoutProbe`), docking event loop (`TaskbarWindowAnimator`), and Windows 11 Fluent hover token values (`Themes/Win11/Dark.xaml`, `Themes/Win11/Light.xaml`) were adapted from EverythingToolbar.

```
MIT License

Copyright (c) 2023 Stephan Rumswinkel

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

---

### InnoDependencyInstaller

- **Project:** [InnoDependencyInstaller](https://github.com/stefansundin/innodependencyinstaller)
- **Author:** Stefan Sundin and contributors
- **License:** MIT License (Copyright © 2016-2023 Stefan Sundin)

Used in `installer/InnoDependencyInstaller/` to automatically verify and install .NET Desktop Runtime dependencies during setup.

---

### MouseKeyHook (globalmousekeyhook)

- **Project:** [globalmousekeyhook](https://github.com/gmamaladze/globalmousekeyhook)
- **Author:** George Mamaladze and contributors
- **License:** MIT License (Copyright © 2010-2018 George Mamaladze)

Used in `src/StudyCafe.Companion/Input/GlobalInputHook.cs` to monitor global low-level mouse (`WH_MOUSE_LL`) and keyboard (`WH_KEYBOARD_LL`) events for active usage detection.

```
The MIT License (MIT)

Copyright (c) 2010-2018 George Mamaladze

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```
