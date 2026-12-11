# Production Packaging & Trusted Deployment Guide

This guide covers packaging the harvester as a standard Autodesk Autoloader `.bundle` and deploying it without disabling AutoCAD's `SECURELOAD` protection.

---

## 1. Building the `.bundle`

1. Build the Release solution:
   ```powershell
   dotnet build AEC_Batch_Data_Haravester.slnx -c Release
   ```
2. Assemble `dist\AEC_Batch_Data_Haravester.bundle`:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\build-bundle.ps1
   ```
   Optional Authenticode signing (recommended before enterprise rollout):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\build-bundle.ps1 -SignCertThumbprint <SHA1_THUMBPRINT>
   ```

The resulting bundle layout:

```text
AEC_Batch_Data_Haravester.bundle/
  PackageContents.xml
  README.md
  harvest.config.example.json
  Contents/
    2026/
      AEC_Batch_Data_Haravester.dll
      AEC_Batch_Data_Haravester.Core.dll
      AEC_Batch_Data_Haravester.deps.json
```

`build-bundle.ps1` verifies that `PackageContents.xml` parses as valid XML, `AppVersion` matches both `.csproj` `<Version>` elements, and no Autodesk runtime DLLs (`ac*mgd*.dll`, `AdWindows*.dll`, `Aec*.dll`) are accidentally bundled alongside the plug-in.

---

## 2. Installing for Desktop AutoCAD & Core Console

Copy `AEC_Batch_Data_Haravester.bundle` to one of AutoCAD 2026's standard Autoloader locations:

- **Per-machine (recommended for server/batch runners):**
  `%ProgramData%\Autodesk\ApplicationPlugins\AEC_Batch_Data_Haravester.bundle`
- **Per-user:**
  `%AppData%\Autodesk\ApplicationPlugins\AEC_Batch_Data_Haravester.bundle`

`LoadOnCommandInvocation="True"` in [PackageContents.xml](../packaging/PackageContents.xml) ensures AutoCAD loads the assembly cleanly when `Extract_BOM` or `HarvestBatch` runs.

---

## 3. Keeping `SECURELOAD = 1` Enabled (`TRUSTEDPATHS`)

During development, `RunPipeline.bat` toggles `SECURELOAD 0` / `NETLOAD` / `SECURELOAD 1` so ad-hoc build outputs under `bin\` load without prompt.

For hardened production servers:

1. Deploy `AEC_Batch_Data_Haravester.bundle` into `%ProgramData%\Autodesk\ApplicationPlugins\` (which AutoCAD treats as a trusted application plugins location when signed, or add `...\Contents\2026\` explicitly to `TRUSTEDPATHS`).
2. Add the folder to AutoCAD's `TRUSTEDPATHS` system variable (`Options -> Files -> Trusted Locations`, or scripted profile deployment).
3. Run the batch pipeline with trusted-mode enabled so Core Console scripts never disable `SECURELOAD`:
   - `RunPipeline.bat`: set `AEC_HARVEST_TRUSTED=1`
   - `.NET CLI`: pass `aec-harvest run --trusted ...`
