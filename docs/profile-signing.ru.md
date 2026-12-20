# Подпись профиля CUSTOS для Linux

Автору нужны Python 3, OpenSSL и клиент CUSTOS с поддержкой подписанных профилей.
Сеть для подписи и установки не требуется. В примере используется
[учебный профиль office-example](../client/tests/fixtures/profiles/office.json).

## Создать ключ автора

На доверенной машине один раз создайте зашифрованный ключ ECDSA P-256 за пределами
репозитория. Сохраните резервную копию ключа отдельно. Пароль вводите в терминале
по запросу OpenSSL. Не передавайте ключ или пароль в Git, CI и получателям профиля.

```bash
key="$HOME/.config/custos/profile-signing/author.pem"
(
  set -eu
  umask 077
  mkdir -p "$(dirname "$key")"
  test ! -e "$key" && test ! -L "$key" || exit 1
  openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:prime256v1 -aes-256-cbc -out "$key"
)
```

## Проверить и подписать

Из корня репозитория в том же терминале выполните

```bash
profile=client/tests/fixtures/profiles/office.json
custos profile validate < "$profile" &&
  python3 client/tools/sign-profile.py --key "$key" "$profile" > package.json &&
  custos profile inspect < package.json
```

OpenSSL может запросить пароль дважды. Скрипт проверяет подпись и выводит пакет
в стандартный вывод. В поток ошибок при успехе попадает только отпечаток ключа
из 64 шестнадцатеричных знаков. Это SHA-256 открытого ключа в формате DER SPKI.
Передавайте пакет только после успешной проверки всех трёх команд.

Подпись ECDSA с SHA-256 охватывает исходные байты JSON, включая пробелы и переводы
строк. [Профиль](application-profiles.ru.md) в UTF-8 без BOM занимает до 64 КиБ,
пакет до 96 КиБ. В пакете видны все данные профиля. Не включайте в него секреты.

## Установить на сервере

Передайте `package.json` администратору. Отпечаток вручите лично на бумаге или сверьте
по заранее известному телефону. Сравните все 64 знака с выводом `inspect`. Тот, кто
подменил пакет, может приложить к нему и свой отпечаток.

```bash
custos profile inspect < package.json
sudo custos profile install --trust HEX < package.json
```

Вместо `HEX` укажите независимо проверенный отпечаток автора. Изучите предлагаемые
изменения, особенно пути и поля конфигурации БД. Для подтверждения повторите команду
с кодом из строки `--accept` предварительного просмотра. Ниже `CODE` обозначает этот
код. Вариант с `--file` читает пакет из файла вместо стандартного ввода.

```bash
sudo custos profile install --trust HEX --accept CODE --file package.json
sudo custos profile installed
sudo custos profile installed office-example
sudo custos profile installed office-example --revision 1
```

## Обновить профиль

Сохраните `id`, увеличьте `revision` при любом изменении файла и подпишите новую
редакцию тем же ключом. Повторите проверку, просмотр разницы и подтверждение.
Если отпечаток изменился, остановитесь и свяжитесь с автором. Ключ закреплён за
идентификатором профиля. Установка новой редакции не меняет существующие задания.
