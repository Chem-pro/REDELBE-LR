# REDELBE's Last Raikiri

This is the compatible version of Dead or Alive 6 REDELBE made by vagonumero13

Add to Dead or Alive 6 Last Round game directory.

In "installation," installing REDELBE LR will install everything you need in the "REDELBE's Last Raikiri" folder and bridge the Katana mod manager and REDELBE LR. REDELBE.ini is the same as in DoA6. Most features are not implemented yet. 

Once you add Layer2 mods, you need to press sync to have the mod manager and REDELBE LR share with each other. I'm looking to see if I can make a more "drag-and-drop" installation, but that will make the loader too big when downloading.

Tools used: ChatGPT Astra, REDELBE v3.0. 


Preview: https://youtu.be/Xx5AVRevxg0

---

## Fork Updates (`REDELBE_LR_Sync_Extended`)

This fork adds an updated `REDELBE_LR_Sync.exe` under `src/` (built on .NET 8 with `Kashira.Core`) to support extended Layer2 materials and textures (`.dokpatch.json`, `newMaterials`, `ceTextures`, `matTextures`, and custom `.ktid`/`.g1t` material loading).

### Source Layout
- `src/REDELBE_LR_Sync_Extended/` — Extended `REDELBE_LR_Sync` implementation
- `src/REDELBE_LR_Sync_Extended.Tests/` — xUnit test suite
- `src/Kashira.Core/` — Shared RDB/DOK/DokPatch core library

### Build & Test (.NET 8 SDK)
```powershell
dotnet test src/REDELBE_LR_Sync_Extended.Tests/REDELBE_LR_Sync_Extended.Tests.csproj
dotnet publish src/REDELBE_LR_Sync_Extended/REDELBE_LR_Sync_Extended.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish_win64
```

### For Users (Pre-built Update)
Download `REDELBE_LR_Sync.exe` from the **Releases** tab and drop it into your `Dead or Alive 6 Last Round` game directory, overwriting the existing file from `REDELBE_LR_Alpha_152a_Title_Update_20261125`.

---

## Credits
- **vagonumero13** — Original REDELBE (`REDELBE v3.0`) for Dead or Alive 6
- **2023PerfectDark** — Original [REDELBE's Last Raikiri](https://github.com/2023PerfectDark/REDELBE-s-Last-Raikiri) (`REDELBE_LR`)
- **umin135** — [KashiraModManager](https://github.com/umin135/KashiraModManager) (`Kashira.Core` RDB/DOK/DokPatch library)
- **Chem-pro** — Fork maintainer & `REDELBE_LR_Sync_Extended` updates

## License
The `REDELBE_LR_Sync_Extended` additions in this fork are released under the [MIT License](LICENSE). Original upstream components (`REDELBE`, `REDELBE-s-Last-Raikiri`, and `KashiraModManager`) remain subject to their respective authors' rights.
