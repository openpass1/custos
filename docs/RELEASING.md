# Release CUSTOS

[По-русски](RELEASING.ru.md)

Run [Actions → Release](https://github.com/openpass1/custos/actions/workflows/release.yml) from `main` after
merging the changes. Use the version in the top section of the corresponding changelog.
For a full release, use **Run workflow** three times. Select `server` for the control panel,
`client` with all four checkboxes selected for Windows, macOS and Linux, then `client-legacy` for Legacy.
Each part has its own version and draft. The platform checkboxes apply only to `client`.

| Release | Select | Files to check in the draft |
| --- | --- | --- |
| Standard Windows | `client` and **Windows** | `CUSTOS-Setup-<version>.exe` and `custos-<version>.zip` |
| macOS | `client` and **macOS** | `Custos-<version>.pkg` and `custos-macos-<version>.zip` |
| Linux agent | `client` and **Linux**, clear **Linux Desktop** if releasing only the server agent | `custos-linux-<version>.zip`, `custos-linux-x64.tar.gz` and `custos-linux-arm64.tar.gz` |
| Linux Desktop | `client`, **Linux** and **Linux Desktop** | The Linux agent files, plus DEB, RPM and standalone GUI archives for x64 and ARM64 |
| Windows 7 SP1 and 8.1 | `client-legacy` | `CUSTOS-Legacy-Setup-<version>.exe` and `custos-legacy-<version>.zip` |
| CUSTOS Control Panel | `server` | `custos-server-<version>.zip`, `install.sh` and `CUSTOS-Monitor-Setup-<version>-x64.exe` |

## Choose the version

- Windows, macOS and Linux share [one changelog](../client/CHANGELOG.md) and the `client-v<version>` tag series.
  Leave selected only the platforms you are releasing. To publish several at once, select them in the same run.
  One published tag is used for that release. A later platform release takes the next available version.
- Legacy has [its own changelog](../client/CHANGELOG-legacy.md) and `client-legacy-v<version>` tags.
  Keep Windows 7 SP1 and 8.1 maintenance releases on 1.1.x independently of the standard client version.
- For the control panel, the [changelog](../server/CHANGELOG.md) and `VERSION` in
  [`server/src/App.php`](../server/src/App.php) must agree. The tag is `server-v<version>`.
- Use three numbers, such as `1.5.6`. If the top changelog entry is still unreleased, update it in place.
  After a version is published, start a new top entry for the next release.

## Check and publish the draft

1. Wait for the workflow to finish successfully. Open the new draft on
   [Releases](https://github.com/openpass1/custos/releases). Verify the version, the files for the selected platforms
   and the hashes in `SHA256SUMS.txt`. For Linux Desktop, check the DEB and RPM for each architecture alongside
   the shared Linux update ZIP. The control panel uses that ZIP to determine which DEB or RPM to install.
2. Check the generated release notes and the links to the installation guides.
3. For a stable release, leave **Set as a pre-release** clear. For Preview, select it before clicking
   **Publish release**. GitHub creates the tag when you publish the draft. Stable clients skip pre-releases.
   Preview clients also consider pre-releases that contain their package.
4. Open the published release and verify the assets. For managed clients, follow
   [the control panel deployment instructions](../server/INSTALL.en.md#deploy-client-updates) to make the package
   available to machines. The ZIP packages are for the control panel. Users install the EXE, PKG, DEB, RPM or Linux archive.
