"""从原版服务端抓 update_tags，插进 Resources/registry_blob.bin 的 finish_configuration 之前。

客户端的方块 / 物品 / 流体 / 实体标签全靠服务端在配置阶段下发，不发的话全部是空的：
原版流体渲染按 #minecraft:lava 挑贴图，岩浆就被画成水；水、梯子、藤蔓这些按标签判定的物理也会失效。

用法：
  1. 起一个原版 1.21.1 服务端，server.properties 里设
       online-mode=false
       network-compression-threshold=-1
  2. python3 tools/add_vanilla_tags.py 127.0.0.1 25565

脚本以离线玩家身份走完登录和配置阶段，记下服务端发的 update_tags，然后断开。
动态注册表（群系、伤害类型等）的标签按条目下标引用，只保留条目顺序和 blob 里完全一致的注册表；
blob 没下发的动态注册表（如附魔）连同标签一起丢掉。重复运行会先去掉旧的 update_tags。
"""
import os
import socket
import struct
import sys
import uuid

BLOB = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'Resources', 'registry_blob.bin')
MC_VERSION = '1.21.1'
PROTOCOL = 767

CB_FINISH, CB_KEEP_ALIVE, CB_PING, CB_REGISTRY_DATA, CB_UPDATE_TAGS, CB_KNOWN_PACKS = 3, 4, 5, 7, 13, 14
SB_KEEP_ALIVE, SB_PONG, SB_KNOWN_PACKS = 4, 5, 7


def varint(v):
    v &= 0xFFFFFFFF
    out = b''
    while True:
        if v & ~0x7F == 0:
            return out + bytes([v])
        out += bytes([(v & 0x7F) | 0x80])
        v >>= 7


def string(s):
    b = s.encode()
    return varint(len(b)) + b


def frame(packet_id, body=b''):
    p = varint(packet_id) + body
    return varint(len(p)) + p


class Reader:
    def __init__(self, data, pos=0):
        self.data, self.pos = data, pos

    def varint(self):
        r = s = 0
        while True:
            b = self.data[self.pos]
            self.pos += 1
            r |= (b & 0x7F) << s
            s += 7
            if b < 0x80:
                return r

    def string(self):
        return self.take(self.varint()).decode()

    def take(self, n):
        self.pos += n
        return self.data[self.pos - n:self.pos]

    def skip(self, n):
        self.pos += n

    def u16(self):
        return struct.unpack('>H', self.take(2))[0]

    def i32(self):
        return struct.unpack('>i', self.take(4))[0]

    def skip_nbt(self, tag):
        fixed = {1: 1, 2: 2, 3: 4, 4: 8, 5: 4, 6: 8}
        if tag in fixed:
            self.skip(fixed[tag])
        elif tag in (7, 11, 12):
            self.skip(self.i32() * {7: 1, 11: 4, 12: 8}[tag])
        elif tag == 8:
            self.skip(self.u16())
        elif tag == 9:
            inner = self.take(1)[0]
            for _ in range(self.i32()):
                self.skip_nbt(inner)
        elif tag == 10:
            while True:
                t = self.take(1)[0]
                if t == 0:
                    return
                self.skip(self.u16())
                self.skip_nbt(t)
        else:
            raise ValueError('unknown NBT tag %d' % tag)


def split_frames(blob):
    """blob → [(packet_id, 整帧字节, 包体)]"""
    out, r = [], Reader(blob)
    while r.pos < len(blob):
        start = r.pos
        n = r.varint()
        end = r.pos + n
        body = Reader(blob, r.pos)
        pid = body.varint()
        out.append((pid, blob[start:end], blob[body.pos:end]))
        r.pos = end
    return out


def registry_entries(body):
    r = Reader(body)
    reg = r.string()
    ids = []
    for _ in range(r.varint()):
        ids.append(r.string())
        if r.take(1)[0]:
            r.skip_nbt(r.take(1)[0])
    return reg, ids


def parse_tags(body):
    r = Reader(body)
    regs = []
    for _ in range(r.varint()):
        reg, tags = r.string(), []
        for _ in range(r.varint()):
            name = r.string()
            tags.append((name, [r.varint() for _ in range(r.varint())]))
        regs.append((reg, tags))
    return regs


def encode_tags(regs):
    body = varint(len(regs))
    for reg, tags in regs:
        body += string(reg) + varint(len(tags))
        for name, ids in tags:
            body += string(name) + varint(len(ids)) + b''.join(varint(i) for i in ids)
    return frame(CB_UPDATE_TAGS, body)


def recv_packet(sock):
    def byte():
        c = sock.recv(1)
        if not c:
            raise EOFError('server closed the connection')
        return c[0]
    n = s = 0
    while True:
        b = byte()
        n |= (b & 0x7F) << s
        s += 7
        if b < 0x80:
            break
    data = b''
    while len(data) < n:
        c = sock.recv(n - len(data))
        if not c:
            raise EOFError('server closed the connection')
        data += c
    r = Reader(data)
    pid = r.varint()
    return pid, data[r.pos:]


def capture(host, port):
    """以离线玩家身份走完配置阶段，返回原版服务端下发的 (registry_data 列表, update_tags 包体)"""
    sock = socket.create_connection((host, port), timeout=30)
    sock.sendall(frame(0, varint(PROTOCOL) + string(host) + struct.pack('>H', port) + varint(2)))
    sock.sendall(frame(0, string('tag_dump') + uuid.uuid4().bytes))
    pid, body = recv_packet(sock)
    if pid != 2:
        raise RuntimeError('expected login success, got packet %d (online-mode / compression on?)' % pid)
    sock.sendall(frame(3))                                   # login_acknowledged
    registries, tags = [], None
    while True:
        pid, body = recv_packet(sock)
        if pid == CB_KNOWN_PACKS:
            sock.sendall(frame(SB_KNOWN_PACKS, varint(1) + string('minecraft') + string('core') + string(MC_VERSION)))
        elif pid == CB_KEEP_ALIVE:
            sock.sendall(frame(SB_KEEP_ALIVE, body))
        elif pid == CB_PING:
            sock.sendall(frame(SB_PONG, body))
        elif pid == CB_REGISTRY_DATA:
            registries.append(registry_entries(body))
        elif pid == CB_UPDATE_TAGS:
            tags = body
        elif pid == CB_FINISH:
            break
    sock.close()
    if tags is None:
        raise RuntimeError('server finished configuration without update_tags')
    return dict(registries), tags


def main():
    host = sys.argv[1] if len(sys.argv) > 1 else '127.0.0.1'
    port = int(sys.argv[2]) if len(sys.argv) > 2 else 25565
    vanilla_regs, vanilla_tags = capture(host, port)

    frames = [f for f in split_frames(open(BLOB, 'rb').read()) if f[0] != CB_UPDATE_TAGS]
    if frames[-1][0] != CB_FINISH:
        raise RuntimeError('registry_blob.bin does not end with finish_configuration')
    blob_regs = dict(registry_entries(body) for pid, _, body in frames if pid == CB_REGISTRY_DATA)

    kept, dropped = [], []
    for reg, tags in parse_tags(vanilla_tags):
        if reg not in vanilla_regs or blob_regs.get(reg) == vanilla_regs[reg]:
            kept.append((reg, tags))      # 内置注册表，或条目顺序和 blob 一致的动态注册表
        else:
            dropped.append(reg)
    tag_frame = encode_tags(kept)

    out = b''.join(f[1] for f in frames[:-1]) + tag_frame + frames[-1][1]
    open(BLOB, 'wb').write(out)
    print('update_tags: %d registries, %d tags, %d bytes' % (
        len(kept), sum(len(t) for _, t in kept), len(tag_frame)))
    if dropped:
        print('dropped (not in blob or different order):', ', '.join(dropped))
    print('registry_blob.bin: %d bytes, %d frames' % (len(out), len(frames) + 1))


if __name__ == '__main__':
    main()
