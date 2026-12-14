# Как выпустить CUSTOS

[English](RELEASING.md)

После слияния изменений запустите [Actions → Release](https://github.com/openpass1/custos/actions/workflows/release.yml)
из ветки `main`. Укажите версию из верхнего раздела журнала изменений нужного компонента.
Для полного выпуска запустите **Run workflow** три раза. Выберите `server` для Monitor,
`client` со всеми четырьмя галочками для Windows, macOS и Linux, затем `client-legacy` для Legacy.
У каждого компонента свой номер версии и отдельный черновик. Галочки платформ учитываются только для `client`.

| Что выпускаем | Что выбрать | Какие файлы проверить в черновике |
| --- | --- | --- |
| Основной Windows-клиент | `client` и **Windows** | `CUSTOS-Setup-<версия>.exe` и `custos-<версия>.zip` |
| macOS | `client` и **macOS** | `Custos-<версия>.pkg` и `custos-macos-<версия>.zip` |
| Linux-агент | `client` и **Linux**. Снимите **Linux Desktop**, если выпускаете только серверный агент | `custos-linux-<версия>.zip`, `custos-linux-x64.tar.gz` и `custos-linux-arm64.tar.gz` |
| Linux Desktop | `client`, **Linux** и **Linux Desktop** | Файлы Linux-агента, пакеты DEB и RPM и архивы графического окна для x64 и ARM64 |
| Windows 7 SP1 и 8.1 | `client-legacy` | `CUSTOS-Legacy-Setup-<версия>.exe` и `custos-legacy-<версия>.zip` |
| CUSTOS Monitor | `server` | `custos-server-<версия>.zip`, `install.sh` и `CUSTOS-Monitor-Setup-<версия>-x64.exe` |

## Выбрать версию

- У Windows, macOS и Linux [общий журнал изменений](../client/CHANGELOG.md) и ряд тегов `client-v<версия>`.
  Оставьте галочки только у выпускаемых платформ. Чтобы выпустить несколько платформ вместе, отметьте их
  в одном запуске. Если очередную платформу выпускаете позже, используйте следующий свободный номер.
- У Legacy [свой журнал изменений](../client/CHANGELOG-legacy.md) и теги `client-legacy-v<версия>`.
- Для Monitor должны совпадать версия в [журнале изменений](../server/CHANGELOG.md) и `VERSION` в
  [`server/src/App.php`](../server/src/App.php). Тег имеет вид `server-v<версия>`.
- Номер состоит из трёх чисел, например `1.5.6`. Если верхний раздел журнала ещё не выпущен, дополняйте его.
  Для следующей версии после публикации создайте новый раздел сверху.

## Проверить и опубликовать черновик

1. Дождитесь успешного завершения workflow. Откройте новый черновик на
   странице [Releases](https://github.com/openpass1/custos/releases). Сверьте версию, файлы выбранных платформ
   и контрольные суммы в `SHA256SUMS.txt`. Для Linux Desktop проверьте DEB и RPM для обеих архитектур вместе
   с общим ZIP обновления Linux. Из ZIP Monitor узнаёт, какие пакеты DEB или RPM можно установить.
2. Проверьте описание выпуска и ссылки на инструкции.
3. Для стабильного выпуска оставьте **Set as a pre-release** выключенным. Для Preview включите его перед
   нажатием **Publish release**. GitHub создаст тег при публикации черновика. Стабильный канал пропускает
   предварительные выпуски, а канал Preview учитывает их, когда в выпуске есть подходящий пакет.
4. Откройте опубликованный выпуск и проверьте скачивание файлов. Для управляемых машин действуйте по
   [инструкции раздачи в Monitor](../server/INSTALL.md#раздать-обновления-клиентам). В Monitor загружается
   ZIP. Для установки пользователи берут EXE, PKG, DEB, RPM или архив Linux.
