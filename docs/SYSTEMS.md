# Adding a Linux machine

The hub watches and controls Linux machines over ssh from this PC.

1. Settings → **Add a system**: a short key (small letters, digits and dashes; `192-0-2-10` in these guides), a name, its network addresses and the user name.
2. The hub shows **one command to run on the new machine** (once, as that user). It:
   - installs the ssh server and adds this PC's public key to `~/.ssh/authorized_keys`,
   - allows reading the CPU power counter without a password (one `sudoers.d` line, checked with `visudo`),
   - turns on `loginctl enable-linger`, so your systemd `--user` services keep running without a login.
3. Click **Check**. The hub also adds a `Host` entry for the machine to this PC's `~/.ssh/config`
   (marked `# added by GPU control hub`) and keeps its address current when you change it.

What the hub needs on the machine: ssh, systemd, `nvidia-smi`. Apps run their servers there as systemd `--user`
units (or plain processes) and name them in `/ask` → `stop.units`, so the hub can stop them when the machine must
make way.

The setup command uses `apt`; on other distributions run the same steps by hand.

## Several addresses (Ethernet, Wi-Fi)

A system can have up to four network addresses, best first (Settings → Edit: one per line, a label then the address).
The hub checks them from this PC and keeps the ssh shortcut on the first one that answers: unplug the Ethernet and
`ssh 192-0-2-10` moves to Wi-Fi within about 20 s; plug it back and it returns after three good checks. Give each address a
fixed lease in your router, so it doesn't change.

## Cable links (Thunderbolt / USB4)

A Thunderbolt or USB4 cable between two machines makes a small private network between them, faster than most home
networks. Settings → **Add a cable link**: a label, the two ends (this PC or a system) and each end's address on the
cable (a private range of its own, say `203.0.113.1` and `203.0.113.2` in these examples, no gateway).

- Set up the cable's network on each end first. Linux: the `thunderbolt_net` module gives a network interface; give it
  the static address (NetworkManager or systemd-networkd). Windows 11: the cable shows up as a "USB4 P2P network
  adapter"; give it the static address in its IPv4 settings.
- Only the two ends use a cable. From this PC the hub uses it first and falls back to the network addresses while it is
  down. Between two systems, apps get the cable address from `GET /address?target=…&from=…` while it's up.
- Measure it before you rely on it: if a cable isn't faster than the network both ways, tick **Backup only** and it is
  used last.
- When the hub closes it puts every ssh shortcut back on the system's first network address.
