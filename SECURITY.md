# Security

The GPU control hub can stop programs on this PC and systemd user services on your Linux machines. It is built to be
reachable only by programs you run:

- It listens on 127.0.0.1 only.
- It refuses any request with an `Origin` header (web pages) and any host name but `127.0.0.1` / `localhost`
  (DNS rebinding).
- Every change needs the app key from `app-key.txt` in the data folder (`X-Hub-Key` header). Keep that folder private.
- It only stops what an app named in its turn (process ids, systemd user units) and refuses protected programs (itself,
  system processes).
- It reaches Linux machines with your own ssh key; the setup command adds one `sudoers.d` line that allows reading the
  CPU power counter and nothing else.

Please report security problems privately through GitHub's "Report a vulnerability" on this repository.
