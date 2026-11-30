# Feladat: Windows Multi-Monitor Profilkezelő és Váltó Alkalmazás (C# WinForms)

Készíts egy teljes, fordítható C# (.NET 8.0 Windows Forms) asztali alkalmazást, amely lehetővé teszi több monitor (4 eltérő méretű és felbontású kijelző) elrendezésének, felbontásának, pozíciójának, állapotának (aktív/kikapcsolt) és DPI nagyítási mértékének elmentését JSON profilokba, valamint a profilok közötti gyors váltást.

## 1. Fő funkciók és felhasználói felület (UI)

1. **System Tray (Tálcaikon) működés:**
   - Az alkalmazás alapértelmezetten háttérben fut egy `NotifyIcon` segítségével (`ApplicationContext` alapú indítás, főablak automatikus megnyitása nélkül).
   - **Bal klikk a tálcaikonon:** Megnyitja a fő vezérlő- és előnézeti ablakot (`MainForm`).
   - **Jobb klikk a tálcaikonon (`ContextMenuStrip`):**
     - Mentett profilok listája (kattintásra azonnali profilváltás, az aktuálisan aktív vagy utoljára betöltött profil pipával jelölve).
     - *Kezelőfelület megnyitása...* (`MainForm`)
     - *Aktuális elrendezés mentése...*
     - *Kilépés*
   - `Mutex` használata, hogy egyszerre csak egy példány futhasson a programból.

2. **Kezelő- és Vizuális Előnézeti Ablak (`MainForm`):**
   - **Bal oldali panel:** A mentett JSON profilok listája (`ListBox` vagy `ListView`), valamint gombok: *Aktiválás*, *Új mentése a jelenlegi állapotból*, *Átnevezés*, *Törlés*, *Profilok mappa megnyitása*.
   - **Jobb oldali panel – Vizuális elrendezés előnézet (Custom `Panel` / `PictureBox` GDI+ rajzolással):**
     - Egy méretarányosan lekicsinyített rajzon ábrázolja a kiválasztott profil (vagy a jelenlegi állapot) monitorjait azok valós `(PositionX, PositionY)` koordinátái és `(Width, Height)` felbontása alapján.
     - Az **aktív monitorok** kiemelt színnel jelenjenek meg, rajtuk jól olvasható felirattal: Monitor neve, felbontás (pl. `3840x2160`), DPI nagyítás (pl. `150%`), és egy jelzés, ha az az elsődleges kijelző (`Primary`).
     - A profilban **kikapcsolt (inaktív) monitorok** is jelenjenek meg szaggatott kerettel / halványított szürke színnel (pl. az előnézet alján vagy oldalán külön sávban), jelezve, hogy fizikailag csatlakoztatva vannak, de ebben a profilban le vannak tiltva.
   - **Alsó információs sáv:** Részletes táblázat vagy lista a kiválasztott profil monitorjainak adatairól.

3. **Biztonsági visszaállító ablak (Failsafe Countdown):**
   - Minden profilváltás előtt készíts egy memóriabeli pillanatképet (snapshot) a váltás előtti aktuális kijelző-konfigurációról.
   - A profil alkalmazása után jelenjen meg egy modális, mindig legfelül lévő (`TopMost = true`) párbeszédablak egy **15 másodperces visszaszámlálóval** (*"Megtartja ezeket a képernyőbeállításokat? Visszaállítás X másodperc múlva..."*).
   - Ha a felhasználó rákattint a **"Megtartás"** gombra, az ablak bezárul.
   - Ha lejár az idő, vagy a **"Visszaállítás"** gombra kattint, a program automatikusan visszaállítja a váltás előtti snapshotot.

## 2. Technikai követelmények és Win32 API implementáció

1. **Kijelzők lekérdezése és módosítása (`user32.dll`):**
   - Használd a CCD (Connecting and Configuring Displays) API-t: `GetDisplayConfigBufferSizes`, `QueryDisplayConfig` (a `QDC_ALL_PATHS` flagekkel, hogy a fizikailag csatlakoztatott, de éppen letiltott monitorok is látszódjanak!), és `SetDisplayConfig`.
   - **Monitor azonosítás:** NE a `\\.\DISPLAY1` nevet használd kulcsként (mert az újraindításkor vagy ki-/bekapcsoláskor megváltozhat), hanem a `DisplayConfigGetDeviceInfo` (`DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME`) által visszaadott **monitor eszköz-útvonalat (`monitorDevicePath`) és EDID gyártói/termék azonosítót** (`edidManufactureId`, `edidProductCodeId`), valamint a barátságos nevet (`monitorFriendlyDeviceName`).
   - **Elsődleges monitor (Primary) kezelése:** A `SetDisplayConfig` hívásakor az elsődlegesnek jelölt monitor `(PositionX, PositionY)` koordinátáját mindig `(0, 0)`-ra kell állítani, és a többi aktív monitor koordinátáját ehhez viszonyítva eltolni (negatív értékek is lehetnek, ha balra vagy felfelé vannak).
   - **Kikapcsolás / Bekapcsolás:** A `DISPLAYCONFIG_PATH_INFO` tömbben az aktív monitoroknál állítsd be a `DISPLAYCONFIG_PATH_ACTIVE` flaget és a megfelelő `sourceMode` / `targetMode` indexeket; a kikapcsoltaknál töröld a `DISPLAYCONFIG_PATH_ACTIVE` flaget.
   - Híváskor használd az `SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES` flageket.

2. **DPI skálázás (Nagyítás mértéke - pl. 100%, 125%, 150%, 175%):**
   - A Windows belső, nem dokumentált `DisplayConfigGetDeviceInfo` / `DisplayConfigSetDeviceInfo` hívásaival (`DISPLAYCONFIG_DEVICE_INFO_GET_DPI_SCALE = -3` és `DISPLAYCONFIG_DEVICE_INFO_SET_DPI_SCALE = -4`) olvasd ki és állítsd be a monitorok relatív DPI skálázási lépcsőjét (`relativeDpiScale`), és képezd le százalékos értékekre (`100, 125, 150, 175, 200, 225, 250, 300`).
   - A DPI beállítást a `SetDisplayConfig` lefutása után alkalmazd az aktív monitorokra.

3. **Adattárolás (JSON):**
   - A profilokat külön `.json` fájlokban tárold az `%AppData%\MonitorProfileSwitcher\Profiles\` mappában (`System.Text.Json` használatával, formázva).
   - Minden profil tartalmazza: `ProfileName`, `CreatedAt`, és a `Monitors` listát (`DevicePath`, `FriendlyName`, `EdidId`, `IsEnabled`, `IsPrimary`, `PositionX`, `PositionY`, `Width`, `Height`, `RefreshRate`, `DpiScalePercent`).

## 3. Elvárt projektstruktúra

Szervezd a kódot tisztán, külön fájlokba:
- `Program.cs` (Mutex + `TrayApplicationContext` indítása)
- `TrayApplicationContext.cs` (Tálcaikon, helyi menü frissítése, ablakok megnyitása)
- `Models/DisplayProfile.cs` és `Models/MonitorConfig.cs`
- `Native/DisplayConfigInterop.cs` (Minden P/Invoke deklaráció, enum és Win32 struktúra pontos memóriakiosztással `[StructLayout]`)
- `Services/DisplayService.cs` (Aktuális állapot kiolvasása, profil alkalmazása, DPI állítás)
- `Services/ProfileRepository.cs` (JSON mentés, betöltés, törlés, átnevezés)
- `Forms/MainForm.cs` (Profilkezelő + GDI+ vizuális monitor elrendezés rajzoló vezérlő)
- `Forms/FailsafeForm.cs` (15 mp-es visszaszámláló ablak)
- `Forms/SaveProfileDialog.cs` (Profil nevének bekérése mentéskor)

## 4. Kérés a megvalósításhoz
- Ne használj külső fizetős vagy elavult NuGet csomagokat; minden Win32 hívást natív C# P/Invoke kóddal oldj meg.
- Adj hozzá részletes hibakezelést (`try-catch` és hibaüzenetek, ha például egy mentett profilban szereplő monitor fizikailag nincs csatlakoztatva).
- Először hozd létre a projektfájlt (`.csproj`) és a teljes fájlstruktúrát, majd implementáld az összes osztályt hiánytalanul, TODO-k és helykitöltők nélkül.