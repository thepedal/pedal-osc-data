"""Print only Pedal Master Loop's readouts from the OSC stream.

Listens on UDP 9000 (close ReVuzz and oscdump.py first: one listener per port)
and prints a line each time Section, Pass, Passes or Status changes. Everything
else in the stream is ignored. Ctrl+C to stop; the lines can be copied as text.

    python mloop_dump.py                 # machine named MLoop, port 9000
    python mloop_dump.py --name mloop2   # another machine name (lower case)
    python mloop_dump.py --port 9001
    python mloop_dump.py --raw           # also show the 0..1 values as sent

Standard library only.
"""
import argparse
import socket
import struct
import time

SCALE = {"section": 512, "pass": 1024, "passes": 1024, "status": 4}
STATUS = {0: "idle", 1: "looping", 2: "last pass -> next", 3: "last pass -> start", 4: "held"}


def read_string(data, i):
    end = data.index(b"\0", i)
    s = data[i:end].decode("ascii", "replace")
    return s, (end + 4) & ~3


def messages(data):
    """Yield (address, [args]) for a message or, recursively, a bundle."""
    if data.startswith(b"#bundle\0"):
        i = 16
        while i + 4 <= len(data):
            (n,) = struct.unpack(">i", data[i:i + 4])
            i += 4
            yield from messages(data[i:i + n])
            i += n
        return
    try:
        addr, i = read_string(data, 0)
        if i >= len(data) or data[i:i + 1] != b",":
            return
        tags, i = read_string(data, i)
        args = []
        for t in tags[1:]:
            if t == "f":
                args.append(struct.unpack(">f", data[i:i + 4])[0]); i += 4
            elif t == "i":
                args.append(struct.unpack(">i", data[i:i + 4])[0]); i += 4
            elif t == "d":
                args.append(struct.unpack(">d", data[i:i + 8])[0]); i += 8
            elif t == "s":
                s, i = read_string(data, i); args.append(s)
            else:
                break
        yield addr, args
    except (ValueError, struct.error):
        return


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--name", default="mloop", help="machine name in the address, lower case")
    ap.add_argument("--port", type=int, default=9000)
    ap.add_argument("--raw", action="store_true", help="also print the 0..1 values as sent")
    a = ap.parse_args()

    prefix = "/rebuzz/param/" + a.name.lower() + "/"
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("0.0.0.0", a.port))
    sock.settimeout(0.5)
    print("listening on %d for %s{section,pass,passes,status}  (Ctrl+C to stop)" % (a.port, prefix))

    raw = {}
    last = None
    t0 = time.time()
    seen_any = False
    packets = 0
    param_machines = {}      # machine name -> set of parameter names seen under /rebuzz/param/
    other = set()            # first parts of every other address
    report_at = t0 + 5

    def report():
        """Say what is arriving, so a wrong name, an unticked box and a silent port look different."""
        if packets == 0:
            print("no OSC at all on port %d. Is ReBuzz running with Pedal OSC Data in the song, and is its"
                  " destination this computer and this port?" % a.port)
            return
        print("%d packets received, but nothing on %s" % (packets, prefix))
        if param_machines:
            print("  machines with exported parameters:")
            for mn in sorted(param_machines):
                names = sorted(param_machines[mn])
                print("    %-16s %s%s" % (mn, ", ".join(names[:8]), " ..." if len(names) > 8 else ""))
            if a.name.lower() in param_machines:
                print("  %s is there but without section / pass / passes / status: tick those four." % a.name)
            else:
                print("  %s is not among them: tick it in Pedal OSC Data's window, or pass --name." % a.name)
        else:
            print("  no /rebuzz/param/ addresses at all, only: %s" % ", ".join(sorted(other)[:6]))
            print("  so no parameters are ticked in Pedal OSC Data, or it is not in this song.")
    try:
        while True:
            try:
                data, _ = sock.recvfrom(65535)
            except socket.timeout:
                data = None
            if not seen_any and time.time() > report_at:
                report()
                report_at = time.time() + 10
            if data is None:
                continue
            packets += 1
            for addr, args in messages(data):
                if addr.startswith("/rebuzz/param/"):
                    parts = addr.split("/")
                    if len(parts) >= 5:
                        param_machines.setdefault(parts[3], set()).add(parts[4])
                else:
                    other.add("/".join(addr.split("/")[:3]))
                if not addr.startswith(prefix) or not args:
                    continue
                key = addr[len(prefix):]
                if key in SCALE and isinstance(args[0], (int, float)):
                    raw[key] = float(args[0])
                    seen_any = True
            if len(raw) < 4:
                continue
            vals = tuple(int(round(raw[k] * SCALE[k])) for k in ("section", "pass", "passes", "status"))
            if vals == last:
                continue
            last = vals
            sec, pas, passes, st = vals
            line = "%8.2fs  section %3d   pass %4d / %-4s  status %d %s" % (
                time.time() - t0, sec, pas, passes if passes else "-", st, STATUS.get(st, "?"))
            if a.raw:
                line += "    raw %.5f %.5f %.5f %.2f" % tuple(raw[k] for k in ("section", "pass", "passes", "status"))
            print(line, flush=True)
    except KeyboardInterrupt:
        print("\nbye")


if __name__ == "__main__":
    main()
