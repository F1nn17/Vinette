# Смена пароля пользователем

Как включить в Vinette смену пароля ящика ([ADR-0022](adr/0022-password-change.md)). Для администратора; пользователь видит в «Настройках» карточку «Пароль».

Vinette пароли не хранит и в хранилище не пишет: он вызывает **ваш небольшой сервис** по HTTP. Что сервис делает с паролем, зависит от того, где у вас живут пароли.

## Включение

```yaml
# Helm (deploy/helm/vinette/values.yaml)
config:
  PasswordChange__Enabled: "true"
  PasswordChange__Url: "https://passwd.mail.example.com/change"   # или http://127.0.0.1:9000/change рядом с приложением
secret:
  existingSecret: vinette-secrets      # в нём ключ VINETTE_PasswordChange__Secret
```

| Ключ | По умолчанию | Что |
| --- | --- | --- |
| `PasswordChange:Enabled` | `false` | Включить смену пароля. В режиме `Auth:Mode=Oidc` не работает: там пароля Vinette нет |
| `PasswordChange:Url` | пусто | Адрес сервиса. Только `https://`; `http://` разрешён к этой же машине (`localhost`, `127.0.0.1`). Редиректы не выполняются |
| `PasswordChange:Secret` | пусто | Общий секрет, не короче 16 знаков; Vinette передаёт его как `Authorization: Bearer …`. Держите в Secret, не в файле |
| `PasswordChange:Timeout` | `00:00:15` | Сколько ждать сервис |
| `PasswordChange:MinLength` | `10` | Минимальная длина нового пароля, которую проверяет сам Vinette |

Без правильных `Url` и `Secret` при `Enabled=true` Vinette не запускается и называет ключ.

## Что получает сервис

```
POST /change
Authorization: Bearer <секрет>
Content-Type: application/json

{"user":"alice@example.com","oldPassword":"…","newPassword":"…"}
```

| Ответ сервиса | Что значит для Vinette |
| --- | --- |
| `2xx` | пароль изменён |
| `400` с телом `{"code":"wrong_password"}` | старый пароль не подошёл |
| любой другой `4xx`, кроме перечисленных ниже (чаще `422`, можно `{"code":"weak"}`) | новый пароль не принят (слабый, был раньше) |
| `401`, `403`, `404`, `405`, `408`, `429`, `5xx`, обрыв, таймаут | сервис недоступен: пользователю «ничего не изменилось, попробуйте позже», в журнале Vinette предупреждение |

Сервис обязан: **сам проверить старый пароль** (не верьте Vinette на слово: сверьте с хранилищем, например `doveadm auth test`), не писать пароли в журналы и ошибки, принимать только запросы с верным секретом, слушать только нужный интерфейс и отвечать быстро.

## Образец: passwd-file Dovecot

Если пароли в файле `passwd-file` (`user:{ARGON2ID}hash::::::`), образец на Python (стандартная библиотека; проверьте на своём сервере и адаптируйте путь, права и схему хеша):

```python
#!/usr/bin/env python3
import hmac, json, os, subprocess, tempfile
from http.server import BaseHTTPRequestHandler, HTTPServer

SECRET = os.environ["PASSWD_SERVICE_SECRET"]
PASSWD = "/etc/dovecot/users"            # файл, который читает Dovecot (passdb passwd-file)
SCHEME = "ARGON2ID"

def verify(user, password):               # то же, что делает Dovecot при входе
    r = subprocess.run(["doveadm", "auth", "test", user], input=password + "\n", text=True, capture_output=True)
    return r.returncode == 0

def hashed(password):
    out = subprocess.run(["doveadm", "pw", "-s", SCHEME, "-p", password], text=True, capture_output=True, check=True)
    return out.stdout.strip()

def rewrite(user, new_hash):
    lines, found = [], False
    with open(PASSWD) as f:
        for line in f:
            name, _, rest = line.rstrip("\n").partition(":")
            if name == user:
                tail = rest.split(":", 1)[1] if ":" in rest else ""
                line, found = f"{name}:{new_hash}:{tail}\n", True
            else:
                line = line if line.endswith("\n") else line + "\n"
            lines.append(line)
    if not found:
        raise KeyError(user)
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(PASSWD))
    with os.fdopen(fd, "w") as f:
        f.writelines(lines)
    os.chmod(tmp, 0o640)                  # владелец и группа dovecot как у исходного файла: настройте chown
    os.replace(tmp, PASSWD)

class H(BaseHTTPRequestHandler):
    def reply(self, status, body=None):
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        if body: self.wfile.write(json.dumps(body).encode())
    def do_POST(self):
        if not hmac.compare_digest(self.headers.get("Authorization", ""), "Bearer " + SECRET):
            return self.reply(401)
        data = json.loads(self.rfile.read(min(int(self.headers.get("Content-Length", 0)), 8192)))
        user, old, new = data["user"], data["oldPassword"], data["newPassword"]
        if not verify(user, old):
            return self.reply(400, {"code": "wrong_password"})
        try:
            rewrite(user, hashed(new))
        except KeyError:
            return self.reply(422, {"code": "unknown_user"})
        self.reply(204)
    def log_message(self, *args):         # никаких паролей и пользователей в журнал
        pass

HTTPServer(("127.0.0.1", 9000), H).serve_forever()
```

Остальные хранилища: SQL — `UPDATE users SET password = %s WHERE email = %s` с хешем от `doveadm pw`; LDAP — `ldappasswd`/модификация `userPassword`; docker-mailserver — `setup email update <адрес> <пароль>` в контейнере. Схема одна: проверить старый пароль, записать новый, ответить кодом из таблицы.

## Что видит пользователь и что происходит после смены

- Старый пароль спрашивается заново; неверный считается как неверный пароль при входе и после нескольких подряд блокирует попытки.
- После успешной смены **на всех других устройствах нужно войти заново**; этот браузер остаётся в системе. Отложенные письма возвращаются в «Черновики» (в очереди лежал старый пароль).
- В журнале аудита: `auth.password_change` (`succeeded`, `failed`, `refused`, `unavailable`, `throttled`), без паролей.
