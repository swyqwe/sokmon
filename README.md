# Monitor profilkezelő (SokMon)

Windows tálcaalkalmazás több monitor elrendezésének mentésére és a mentett elrendezések közötti gyors váltásra. A program profilba menti a monitorok helyzetét, felbontását, frissítési frekvenciáját, elforgatását, be-/kikapcsolt állapotát és DPI nagyítását, majd egy kattintással visszaállítja őket.

A program C# nyelven, .NET 8 Windows Forms alatt készült, és a Windows CCD (Connecting and Configuring Displays) API-ját használja közvetlen P/Invoke hívásokkal, külső NuGet csomag nélkül.

## Funkciók

- **Tálcaikonos működés:** a program a háttérben fut, egyszerre csak egy példányban.
  - Bal klikk az ikonon: a kezelőfelület megnyitása.
  - Jobb klikk: a mentett profilok listája (pipa jelöli az aktív profilt), mentés és kilépés.
- **Profilkezelés:** mentés a jelenlegi állapotból, aktiválás, átnevezés, törlés és a profilok mappájának megnyitása.
- **Vizuális előnézet:** méretarányos rajz a monitorokról a valós koordinátáik alapján.
  - Az elsődleges monitor kiemelt színű.
  - A kikapcsolt monitorok szaggatott kerettel, külön sávban jelennek meg.
  - A profilban szereplő, de nem csatlakoztatott monitorokat piros szaggatott keret jelzi.
- **Részletes táblázat:** monitoronként a felbontás, a pozíció, a frekvencia, a DPI, az elforgatás, az EDID és az eszköz-útvonal.
- **Biztonsági visszaállítás:** váltás előtt a program pillanatképet készít a jelenlegi állapotról.
  - A váltás után egy 15 másodperces visszaszámláló jelenik meg, és ha nem nyomod meg a **Megtartás** gombot, automatikusan visszaáll az előző beállítás.
  - Ha a pontos visszaállítás nem sikerül, a program a mentett elrendezés alapján próbálkozik. Végső esetben minden csatlakoztatott monitort kiterjesztett módba kapcsol.
- **DPI nagyítás:** monitoronként 100–500%. Ha egy monitor nem támogatja a kért értéket, a legközelebbit állítja be, és figyelmeztet.
- **Klón mód:** az azonos pozíciójú és méretű monitorok közös képet kapnak.

## Követelmények

- Windows 10 vagy 11, WDDM-es videokártya-illesztőprogrammal
- .NET 8 SDK vagy újabb a fordításhoz (a .NET 9 és 10 SDK is használható)
- Futtatáshoz a .NET 8 Desktop Runtime

## Fordítás és futtatás

```powershell
git clone https://github.com/swyqwe/sokmon.git
cd sokmon
dotnet build -c Release
dotnet run -c Release
```

Visual Studio 2022 (17.13 vagy újabb) vagy Rider alatt nyisd meg a `MonitorProfileSwitcher.slnx` fájlt.

Egyetlen önálló `.exe` fájl készítése:

```powershell
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Használat

1. Állítsd be a monitorokat a Windows megjelenítési beállításaiban.
2. A tálcaikon jobb klikkes menüjében válaszd az **Aktuális elrendezés mentése...** pontot, és adj nevet a profilnak.
3. Ismételd meg a többi elrendezéssel is.
4. Váltáshoz kattints egy profilra a tálcamenüben, vagy a kezelőfelületen válaszd ki, és nyomd meg az **Aktiválás** gombot.
5. A visszaszámláló ablakban erősítsd meg az új beállítást a **Megtartás** gombbal.

Billentyűparancsok a kezelőfelületen: **Enter** aktiválás, **F2** átnevezés, **Del** törlés, **F5** frissítés.

## Profilok tárolása

A profilok külön JSON fájlokban vannak a `%AppData%\MonitorProfileSwitcher\Profiles\` mappában. Az utoljára aktivált profil neve a `%AppData%\MonitorProfileSwitcher\settings.json` fájlba kerül.

Példa egy monitor bejegyzésére:

```json
{
  "ProfileName": "Iroda",
  "CreatedAt": "2026-11-30T15:33:37+01:00",
  "Monitors": [
    {
      "DevicePath": "\\\\?\\DISPLAY#SAM7186#5&315304d2&0&UID4353#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
      "FriendlyName": "LS32A80",
      "EdidId": "SAM7186",
      "IsEnabled": true,
      "IsPrimary": true,
      "PositionX": 0,
      "PositionY": 0,
      "Width": 3840,
      "Height": 2160,
      "RefreshRate": 60,
      "DpiScalePercent": 150,
      "Rotation": 0
    }
  ]
}
```

| Mező | Jelentés |
|---|---|
| `DevicePath` | A monitor eszköz-útvonala, ez az elsődleges azonosító |
| `FriendlyName` | A monitor neve |
| `EdidId` | Gyártókód és termékkód az EDID-ből (pl. `SAM7186`) |
| `IsEnabled` / `IsPrimary` | Bekapcsolt, illetve elsődleges monitor |
| `PositionX`, `PositionY` | Pozíció az asztalon, az elsődleges monitor a (0, 0) |
| `Width`, `Height` | Felbontás |
| `RefreshRate` | Frissítési frekvencia Hz-ben |
| `DpiScalePercent` | DPI nagyítás százalékban |
| `Rotation` | Elforgatás fokban (0, 90, 180, 270) |

## Működés röviden

- **Monitorok azonosítása:** a program nem a `\\.\DISPLAYn` nevet használja, mert az újraindításkor megváltozhat. Ehelyett a monitor eszköz-útvonala alapján párosít. Ha az nem egyezik, az EDID-azonosító és a név, végül az EDID-azonosító alapján keres.
- **Kijelzők lekérdezése:** a `QueryDisplayConfig` hívás a `QDC_ALL_PATHS` kapcsolóval a csatlakoztatott, de kikapcsolt monitorokat is látja.
- **Profil alkalmazása:** a `SetDisplayConfig` hívás az `SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES` kapcsolókat kapja.
  - Előtte egy próbaváltás (`SDC_VALIDATE`) ellenőrzi, hogy a konfiguráció érvényes-e.
  - Ha nem az, a program egyszerűsített változatokkal próbálkozik.
- **DPI nagyítás:** a `DisplayConfigGetDeviceInfo` és a `DisplayConfigSetDeviceInfo` nem dokumentált `-3` és `-4` típuskódjaival működik, a kijelzőváltás után.

## Projektstruktúra

```
Program.cs                      Belépési pont, egypéldányos futás (Mutex)
TrayApplicationContext.cs       Tálcaikon, menü, a profilváltás folyamata
Models/
  DisplayProfile.cs             Profil adatmodell
  MonitorConfig.cs              Monitor adatmodell
Native/
  DisplayConfigInterop.cs       P/Invoke deklarációk, Win32 struktúrák és enumok
Services/
  DisplayService.cs             Lekérdezés, profil alkalmazása, DPI, pillanatkép
  ProfileRepository.cs          JSON mentés, betöltés, átnevezés, törlés
Forms/
  MainForm.cs                   Kezelőfelület és az előnézetet rajzoló vezérlő
  FailsafeForm.cs               15 másodperces megerősítő ablak
  SaveProfileDialog.cs          Profilnév bekérése
```

## Ismert korlátok

- A DPI-állítás nem dokumentált Windows API-ra épül, ezért egy jövőbeli Windows-frissítés megváltoztathatja a működését.
- A profil csak a rendszer által támogatott módokat tudja beállítani. Ha egy felbontás vagy frekvencia nem elérhető, a Windows a legközelebbit választja, és a program figyelmeztet.
- Ha két azonos típusú monitort más csatlakozóba dugsz át, megváltozik az eszköz-útvonaluk. A program ilyenkor is megtalálja őket, de a két monitor szerepe felcserélődhet.
- Távoli asztali kapcsolaton keresztül és zárolt képernyőn a Windows nem engedi a kijelzők átállítását.
