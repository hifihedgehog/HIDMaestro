"""Which HID devices are HIDMaestro's, and which controller each belongs to.

A controller gives the serial number a real device of its kind gives, and many
have none, so a serial number does not tell. The device node above the HID
device does: the UMDF2 driver's nodes are named HM_ and the controller's index.
"""
from __future__ import annotations

import ctypes
import re

_NODE = re.compile(r"\\HM_(\d{4,8})$", re.IGNORECASE)


def controller_index(path: bytes | str) -> int | None:
    """The index of the UMDF2 controller a hidapi path belongs to, or None for
    another device, and for a controller created with an identity key of the
    program's own, whose node carries no index."""
    if isinstance(path, bytes):
        path = path.decode(errors="replace")
    part = path.split("#")  # \\?\HID#<device>#<instance>#{<class>}
    if len(part) < 4:
        return None
    cfg = ctypes.WinDLL("cfgmgr32")
    node = ctypes.c_uint32()
    if cfg.CM_Locate_DevNodeW(ctypes.byref(node), f"HID\\{part[1]}\\{part[2]}", 0) != 0:
        return None
    name = ctypes.create_unicode_buffer(512)
    for _ in range(3):
        if cfg.CM_Get_Parent(ctypes.byref(node), node, 0) != 0:
            return None
        if cfg.CM_Get_Device_IDW(node, name, len(name), 0) != 0:
            return None
        found = _NODE.search(name.value)
        if found:
            return int(found.group(1))
    return None
