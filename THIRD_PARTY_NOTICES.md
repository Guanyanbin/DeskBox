# Third-Party Notices & Open-Source Attributions

DeskBox itself (`src/` and `src_sensor/`) is original open-source software released under the **MIT License**.

To provide optional hardware telemetry and fan integration out of the box without any closed-source drivers, DeskBox integrates with the following open-source projects:

---

## 1. PawnIO & PawnIO.Modules (Optional CPU Temperature Driver)

- **Author**: namazso (`namazso.eu`)
- **Repositories**:
  - Driver: https://github.com/namazso/PawnIO
  - Signed Modules: https://github.com/namazso/PawnIO.Modules
- **Licenses**:
  - **PawnIO**: GNU General Public License v2.0 (GPL-2.0) with linking / DeviceIoControl (`IOCTL`) interface exception
  - **PawnIO.Modules** (`AMDFamily17.bin`, `IntelMSR.bin`): GNU Lesser General Public License v2.1 (LGPL-2.1)
- **How DeskBox uses it**:
  - The optional portable release bundle includes the **unmodified, officially signed** `PawnIO_setup.exe` (v2.2.0, `SHA-256: 1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032`) inside `components/`.
  - It is **never installed automatically**. It is only installed when a user explicitly clicks **"Enable CPU Temp Sensor"** from the Performance Monitor context menu.
  - `DeskBoxSensor.exe` communicates with PawnIO exclusively through standard Windows `DeviceIoControl` (`IOCTL`) calls and embeds only the official signed read-only thermal modules (`AMDFamily17.bin` / `IntelMSR.bin`).

---

## 2. FanControl (Optional Dynamic Cooling Fan Integration)

- **Author**: Rémi Mercier (`Rem0o`)
- **Repository**: https://github.com/Rem0o/FanControl.Releases
- **How DeskBox uses it**:
  - FanControl is **not bundled** with DeskBox.
  - If FanControl is already installed on the user's PC, DeskBox automatically detects it and displays live animated cooling fan turbines inside the Performance Monitor card. If FanControl is not installed, the cooling fan section automatically hides with zero errors.
