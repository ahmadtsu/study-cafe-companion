# Attribution & Third-Party Notices

This project incorporates design concepts, UI Automation taskbar layout probing, taskbar child window docking, and theme tokens adapted from:

## EverythingToolbar
- **Author**: Stephan Rumswinkel and contributors
- **License**: MIT License (Copyright © 2023 Stephan Rumswinkel)
- **Repository**: https://github.com/srwi/EverythingToolbar

Specific concepts adapted from EverythingToolbar:
- Window docking as `WS_CHILD` into `Shell_TrayWnd`
- Taskbar UI Automation probing (`TaskbarLayoutProbe`)
- Taskbar gliding motion (`TaskbarWindowAnimator`)
- Windows 11 Light and Dark theme color and geometry tokens (`SearchButtonCornerRadius`, `SearchButtonBackground*`)
- Windows 11 context menu styling

## MouseKeyHook (globalmousekeyhook)
- **Author**: George Mamaladze and contributors
- **License**: MIT License (Copyright © 2010-2018 George Mamaladze)
- **Repository**: https://github.com/gmamaladze/globalmousekeyhook

Specific concepts adapted from MouseKeyHook:
- Global low-level mouse and keyboard hooks (`WH_MOUSE_LL`, `WH_KEYBOARD_LL`) via `SetWindowsHookEx`
- SafeHandle lifecycle management (`HookProcedureHandle`)
- Low-level input event dispatching adapted into `GlobalInputHook`
