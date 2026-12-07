"""stock.py - the physical tray as the server knows it (gem slots P1-P9 and the bow). In memory ONLY.

The state is never written to a file: every time the server starts, all nine slots are "present" and the bow is
"present". It is reset again by a Unity client that starts a new session, by a "stock_reset" message, or by
`gem_picker.py stock reset` after the real gems and bow were refilled.

Slot states:   present -> picking -> picked        (picked = suction ON and the arm has left the slot)
                               \\-> failed         (the cycle failed before that)
Bow states:    present -> used
"""

from __future__ import annotations

import threading

SLOTS = tuple(range(1, 10))
PRESENT, PICKING, PICKED, FAILED = "present", "picking", "picked", "failed"
BOW_PRESENT, BOW_USED = "present", "used"


class Tray:
    def __init__(self, log=None, on_change=None):
        self._lock = threading.RLock()
        self._log = log or (lambda text: None)
        self._on_change = on_change or (lambda: None)
        self.slots = {n: PRESENT for n in SLOTS}
        self.bow = BOW_PRESENT

    # -- changes -----------------------------------------------------------------------------------------------
    def reset(self, why: str) -> None:
        with self._lock:
            self.slots = {n: PRESENT for n in SLOTS}
            self.bow = BOW_PRESENT
        self._log(f"Tray reset: 9/9 gems, bow present ({why})")
        self._on_change()

    def set_slot(self, slot: int, state: str, why: str = "") -> None:
        with self._lock:
            old = self.slots.get(slot)
            if old is None or old == state:
                return
            self.slots[slot] = state
        self._log(f"tray: slot {slot} {old} -> {state}" + (f" ({why})" if why else ""))
        self._on_change()

    def set_bow(self, state: str, why: str = "") -> None:
        with self._lock:
            old = self.bow
            if old == state:
                return
            self.bow = state
        self._log(f"tray: bow {old} -> {state}" + (f" ({why})" if why else ""))
        self._on_change()

    def fail_unfinished(self, slots, why: str) -> None:
        """A cycle failed: every slot of it that is still "picking" becomes "failed"."""
        for n in slots:
            with self._lock:
                picking = self.slots.get(n) == PICKING
            if picking:
                self.set_slot(n, FAILED, why)

    # -- queries -----------------------------------------------------------------------------------------------
    def present_count(self) -> int:
        with self._lock:
            return sum(1 for s in self.slots.values() if s == PRESENT)

    def check_order(self, picks, reserved=None) -> str:
        """"" if the order can be accepted, else the reason (slots in `reserved` belong to orders still in the queue)."""
        with self._lock:
            for n in picks:
                state = self.slots.get(n)
                if state == PICKED:
                    return f"order rejected: slot {n} already picked"
                if state in (PICKING, FAILED):
                    return f"order rejected: slot {n} is {state}, not present"
                if reserved and n in reserved:
                    return f"order rejected: slot {n} is already in a queued order"
        return ""

    def snapshot(self) -> dict:
        with self._lock:
            return {"slots": {str(n): s for n, s in self.slots.items()}, "bow": self.bow,
                    "gems_left": sum(1 for s in self.slots.values() if s == PRESENT)}

    def text(self) -> str:
        with self._lock:
            cells = " ".join(f"P{n}:{self.slots[n]}" for n in SLOTS)
            return f"{self.present_count()}/9 gems left, bow {self.bow}  [{cells}]"
