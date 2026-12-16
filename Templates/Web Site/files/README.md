# {{Name}}

A web site: `larva build project.queen`, then run the program from this folder and open http://localhost:8080.

It runs on Windows: the sessions and https use the system's cryptography there.

| File | What it has |
| --- | --- |
| `Program.ant` | The routes, the server, how it starts |
| `Settings.ant` | `settings.json`, read; a value in the environment (`SITE_MAIL_PASSWORD`) wins |
| `Store.ant` | The database (SQLite in `data/`) and its migrations |
| `Accounts.ant` | Sign up, sign in, the mail that proves an address |
| `Documents.ant` | The Markdown files of `docs/` as pages |
| `views/` | The pages, a component each |
| `wwwroot/` | Files served as they are |

**https.** Set `https` (`0.0.0.0:443`), `certificate` and `key` (PEM files). They are read again when they change, so a
renewal needs no restart. With https on, what comes over http is sent there.

**Mail.** Fill `mail` so who signs up has to read their mail first: the link in it opens the page where they choose
their name and password. Set `address` to the site's public address: the links start with it. `security` is empty
(STARTTLS), `tls` (port 465) or `none` (only a server on this machine).

**Keys.** `data/keys` has what signs the sessions: only the site's account should be able to read that folder.

**As a Windows service**, from a console with administrator rights:

    sc create {{Name}} binPath= "C:\sites\{{Name}}.exe" start= auto

The program finds its files next to itself when the service manager starts it.
