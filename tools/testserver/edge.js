// An SSH server with an in-memory, Unix-like file system, for the awkward cases server.js can't play:
// permissions, owners, links, refused renames, dropped connections, servers that stop answering.
//   node edge.js <port>
//
// Log in as "<flag>+<flag>…-<anything>" with any password. Each user name has a file system of its own.
// The login is uid 1000, gid 1000, also in group 50. "/" belongs to it.
//
// Flags:
//   resolve      REALPATH follows links, as OpenSSH's does (without it a path only gets tidied up)
//   posix        offers posix-rename@openssh.com
//   locks        a file that is open can't be removed (as on Windows)
//   fixednames   no new files anywhere (as on switches whose "files" are fixed slots)
//   badswap      a rename of a *.part file fails
//   badrestore   a rename of a *.old file fails
//   full         a WRITE past 100,000 bytes of a file fails
//   drop         a WRITE past 100,000 bytes of a file cuts the connection
//   mutewrite    WRITEs past 100,000 bytes of a file are never answered
//   mutelist     READDIR is never answered
//   muteread     READ is never answered
//   deep         every folder holds a folder "a"
//   scpmute      SCP starts, then goes silent
//   scpdrop      SCP starts, then the connection is cut
//   nosftp       no SFTP subsystem
//
// Exec:  seed <base64 JSON array of { path, type?: file|dir|link|fifo, mode?, uid?, gid?, text?, target? }>
//        dump   the whole file system as a JSON array of the same (mode in octal), each with its id ("inode")
'use strict';

const crypto = require('crypto');
const { Server, utils } = require('ssh2');
const { OPEN_MODE, STATUS_CODE: SC } = utils.sftp;

const TYPE = { file: 0o100000, dir: 0o040000, link: 0o120000, fifo: 0o010000 };
const LIMIT = 100000;
const systems = new Map(); // user name -> root node

let lastId = 0;
const node = (type, mode) => ({ id: ++lastId, type, mode, uid: 1000, gid: 1000, kids: type === 'dir' ? new Map() : null, data: Buffer.alloc(0), target: '', open: 0, mtime: 1700000000 });
const rootOf = (user) => {
  if (!systems.has(user)) systems.set(user, node('dir', 0o755));
  return systems.get(user);
};

class Fail extends Error { constructor(code, text) { super(text); this.code = code; } }
const denied = () => new Fail(SC.PERMISSION_DENIED, 'Permission denied');
const missing = () => new Fail(SC.NO_SUCH_FILE, 'No such file');
const failure = (text) => new Fail(SC.FAILURE, text || 'Failure');

const tidy = (p) => {
  const out = [];
  for (const s of p.split('/')) {
    if (s === '' || s === '.') continue;
    if (s === '..') out.pop(); else out.push(s);
  }
  return '/' + out.join('/');
};
const join = (dir, name) => (dir === '/' ? '/' + name : dir + '/' + name);

/** Walks to a path: { node (or null), parent, name, path }. Links on the way are followed; the last one if `follow`. */
function walk(root, path, follow, hops = 0) {
  if (hops > 20) throw failure('Too many links');
  const parts = tidy(path).split('/').filter(Boolean);
  let here = root, at = '/', parent = null;
  for (let i = 0; i < parts.length; i++) {
    if (here.type !== 'dir') throw missing();
    const next = here.kids.get(parts[i]), last = i === parts.length - 1;
    const nextPath = join(at, parts[i]);
    if (!next) {
      if (!last) throw missing();
      return { node: null, parent: here, name: parts[i], path: nextPath };
    }
    if (next.type === 'link' && (!last || follow)) {
      const to = next.target.startsWith('/') ? next.target : join(at, next.target);
      return walk(root, [to, ...parts.slice(i + 1)].join('/'), follow, hops + 1);
    }
    parent = here;
    here = next;
    at = nextPath;
    if (last) return { node: here, parent, name: parts[i], path: at };
  }
  return { node: root, parent: null, name: '', path: '/' };
}

const may = (n, bit) => ((n.mode >> (n.uid === 1000 ? 6 : n.gid === 1000 || n.gid === 50 ? 3 : 0)) & bit) !== 0;
const changeDir = (dir, child) => {
  if (!may(dir, 2) || !may(dir, 1)) throw denied();
  if (child && (dir.mode & 0o1000) && child.uid !== 1000 && dir.uid !== 1000) throw denied(); // sticky
};
const attrsOf = (n) => ({ mode: TYPE[n.type] | n.mode, uid: n.uid, gid: n.gid, size: n.type === 'link' ? n.target.length : n.data.length, atime: n.mtime, mtime: n.mtime });

function rename(root, from, to, over) {
  const a = walk(root, from, false);
  if (!a.node) throw missing();
  const b = walk(root, to, false);
  changeDir(a.parent, a.node);
  changeDir(b.parent, b.node);
  if (b.node && !over) throw failure('File exists');
  a.parent.kids.delete(a.name);
  b.parent.kids.set(b.name, a.node);
}

function setAttrs(n, a) {
  if (a.mode !== undefined) {
    if (n.uid !== 1000) throw denied();
    n.mode = a.mode & 0o7777;
  }
  if (a.uid !== undefined && (a.uid !== n.uid || a.gid !== n.gid)) {
    if (n.uid !== 1000 || a.uid !== n.uid || ![1000, 50].includes(a.gid)) throw denied();
    n.gid = a.gid;
  }
}

function serveSftp(sftp, client, root, flags) {
  const handles = new Map();
  let next = 1;
  const add = (o) => { const h = Buffer.alloc(4); h.writeUInt32BE(next++); handles.set(h.toString('hex'), o); return h; };
  const get = (h) => { const o = handles.get(h.toString('hex')); if (!o) throw failure('Bad handle'); return o; };
  const on = (name, fn) => sftp.on(name, (id, ...args) => {
    try { fn(id, ...args); } catch (e) { sftp.status(id, e.code ?? SC.FAILURE, e.message); }
  });
  const ok = (id) => sftp.status(id, SC.OK);

  if (flags.has('posix')) {
    // ssh2 has no way to announce extensions: put it on the first reply, the version.
    const text = (s) => { const b = Buffer.alloc(4 + s.length); b.writeUInt32BE(s.length); b.write(s, 4); return b; };
    const body = Buffer.concat([Buffer.from([2, 0, 0, 0, 3]), text('posix-rename@openssh.com'), text('1')]);
    const version = Buffer.concat([Buffer.alloc(4), body]);
    version.writeUInt32BE(body.length);
    const proto = sftp._protocol;
    proto.channelData = (id) => { delete proto.channelData; return proto.channelData(id, version); };
    on('EXTENDED', (id, name, data) => {
      if (name !== 'posix-rename@openssh.com') return sftp.status(id, SC.OP_UNSUPPORTED);
      const n = data.readUInt32BE(0);
      const from = data.toString('utf8', 4, 4 + n), to = data.toString('utf8', 8 + n);
      if (flags.has('badswap') && from.endsWith('.part')) throw failure();
      rename(root, from, to, true);
      ok(id);
    });
  }

  on('REALPATH', (id, p) => {
    const path = flags.has('resolve') ? walk(root, p, true).path : tidy(p);
    sftp.name(id, [{ filename: path, longname: path, attrs: {} }]);
  });
  const stat = (follow) => (id, p) => {
    const w = walk(root, p, follow);
    if (!w.node) throw missing();
    sftp.attrs(id, attrsOf(w.node));
  };
  on('STAT', stat(true));
  on('LSTAT', stat(false));
  on('FSTAT', (id, h) => sftp.attrs(id, attrsOf(get(h).node)));

  on('OPEN', (id, p, f) => {
    const w = walk(root, p, true);
    if (w.node) {
      if ((f & OPEN_MODE.CREAT) && (f & OPEN_MODE.EXCL)) throw failure('File exists');
      if (w.node.type === 'fifo') return; // waits for the other end, which never comes
      if (w.node.type !== 'file') throw failure('Is a directory');
      if ((f & OPEN_MODE.WRITE) && !may(w.node, 2)) throw denied();
      if ((f & OPEN_MODE.READ) && !may(w.node, 4)) throw denied();
    } else {
      if (!(f & OPEN_MODE.CREAT)) throw missing();
      if (flags.has('fixednames')) throw failure();
      changeDir(w.parent);
      w.node = node('file', 0o644);
      w.parent.kids.set(w.name, w.node);
    }
    if (f & OPEN_MODE.TRUNC) w.node.data = Buffer.alloc(0);
    w.node.open++;
    sftp.handle(id, add({ node: w.node }));
  });
  on('READ', (id, h, offset, len) => {
    if (flags.has('muteread')) return;
    const part = get(h).node.data.subarray(Number(offset), Number(offset) + Math.min(len, 256 * 1024));
    if (part.length === 0) sftp.status(id, SC.EOF); else sftp.data(id, part);
  });
  on('WRITE', (id, h, offset, data) => {
    const n = get(h).node, end = Number(offset) + data.length;
    if (end > LIMIT) {
      if (flags.has('full')) throw failure('No space left');
      if (flags.has('drop')) return client._sock.destroy();
      if (flags.has('mutewrite')) return;
    }
    if (end > n.data.length) {
      const room = Buffer.alloc(end);
      n.data.copy(room);
      n.data = room;
    }
    data.copy(n.data, Number(offset));
    ok(id);
  });
  on('CLOSE', (id, h) => {
    const o = get(h);
    handles.delete(h.toString('hex'));
    if (o.node) o.node.open--;
    ok(id);
  });

  on('OPENDIR', (id, p) => {
    if (flags.has('deep')) return sftp.handle(id, add({ deep: true }));
    const w = walk(root, p, true);
    if (!w.node) throw missing();
    if (w.node.type !== 'dir') throw failure('Not a directory');
    if (!may(w.node, 4)) throw denied();
    sftp.handle(id, add({ dir: w.node }));
  });
  on('READDIR', (id, h) => {
    if (flags.has('mutelist')) return;
    const o = get(h);
    if (o.done) return sftp.status(id, SC.EOF);
    o.done = true;
    const all = o.deep ? [['a', node('dir', 0o755)]] : [...o.dir.kids];
    if (all.length === 0) return sftp.status(id, SC.EOF);
    sftp.name(id, all.map(([filename, n]) => ({ filename, longname: filename, attrs: attrsOf(n) })));
  });

  on('REMOVE', (id, p) => {
    const w = walk(root, p, false);
    if (!w.node) throw missing();
    if (w.node.type === 'dir') throw failure('Is a directory');
    changeDir(w.parent, w.node);
    if (flags.has('locks') && w.node.open > 0) throw failure('In use');
    w.parent.kids.delete(w.name);
    ok(id);
  });
  on('RMDIR', (id, p) => {
    const w = walk(root, p, false);
    if (!w.node) throw missing();
    if (w.node.type !== 'dir' || w.node.kids.size > 0) throw failure();
    changeDir(w.parent, w.node);
    w.parent.kids.delete(w.name);
    ok(id);
  });
  on('MKDIR', (id, p) => {
    const w = walk(root, p, false);
    if (w.node) throw failure('File exists');
    changeDir(w.parent);
    w.parent.kids.set(w.name, node('dir', 0o755));
    ok(id);
  });
  on('RENAME', (id, from, to) => {
    if (flags.has('badswap') && from.endsWith('.part')) throw failure();
    if (flags.has('badrestore') && from.endsWith('.old')) throw failure();
    rename(root, from, to, false);
    ok(id);
  });
  on('SETSTAT', (id, p, a) => {
    const w = walk(root, p, true);
    if (!w.node) throw missing();
    setAttrs(w.node, a);
    ok(id);
  });
  on('FSETSTAT', (id, h, a) => { setAttrs(get(h).node, a); ok(id); });
}

function seed(root, entries) {
  for (const e of entries) {
    const parts = tidy(e.path).split('/').filter(Boolean);
    let dir = root;
    for (const p of parts.slice(0, -1)) {
      if (!dir.kids.has(p)) dir.kids.set(p, node('dir', 0o755));
      dir = dir.kids.get(p);
    }
    const type = e.type || 'file';
    const n = (parts.length === 0 ? root : dir.kids.get(parts.at(-1))) || node(type, type === 'dir' ? 0o755 : 0o644);
    if (e.mode) n.mode = parseInt(e.mode, 8);
    if (e.uid !== undefined) n.uid = e.uid;
    if (e.gid !== undefined) n.gid = e.gid;
    if (e.text !== undefined) n.data = Buffer.from(e.text, 'utf8');
    if (e.target !== undefined) n.target = e.target;
    if (parts.length) dir.kids.set(parts.at(-1), n);
  }
}

function dump(root) {
  const out = [];
  const visit = (n, path) => {
    const text = n.data.length <= 1000 ? n.data.toString('utf8') : '';
    out.push({ path, id: n.id, type: n.type, mode: n.mode.toString(8), uid: n.uid, gid: n.gid, size: n.data.length, target: n.target, text });
    if (n.kids) for (const [name, kid] of n.kids) visit(kid, join(path, name));
  };
  visit(root, '/');
  return out;
}

const { privateKey } = crypto.generateKeyPairSync('rsa', {
  modulusLength: 2048,
  privateKeyEncoding: { type: 'pkcs1', format: 'pem' },
  publicKeyEncoding: { type: 'pkcs1', format: 'pem' },
});

const server = new Server({ hostKeys: [privateKey] }, (client) => {
  let user = '';
  client.on('error', () => {});
  client.on('authentication', (ctx) => { user = ctx.username; ctx.accept(); });
  client.on('session', (accept) => {
    const session = accept(), root = rootOf(user);
    const flags = new Set(user.split('-')[0].split('+'));
    session.on('sftp', (acceptSftp, reject) => {
      if (flags.has('nosftp')) return reject();
      serveSftp(acceptSftp(), client, root, flags);
    });
    session.on('exec', (acceptExec, _reject, info) => {
      const stream = acceptExec();
      const done = (code) => { stream.exit(code); stream.end(); };
      const [cmd, arg] = info.command.split(' ');
      if (cmd === 'seed') {
        seed(root, JSON.parse(Buffer.from(arg, 'base64').toString('utf8')));
        return done(0);
      }
      if (cmd === 'dump') {
        stream.write(JSON.stringify(dump(root)));
        return done(0);
      }
      if (cmd !== 'scp') {
        stream.stderr.write('unknown command\n');
        return done(127);
      }
      // The start of a copy, and then nothing more (or a cut connection).
      const cut = () => { if (flags.has('scpdrop')) client._sock.destroy(); };
      if (arg === '-t') {
        stream.write('\0');
        stream.once('data', () => {
          stream.write('\0');
          stream.pause();
          setTimeout(cut, 200);
        });
      } else {
        stream.once('data', () => {
          stream.write('C0644 100000000 x\n');
          stream.once('data', () => {
            stream.write(Buffer.alloc(50000, 0x41));
            setTimeout(cut, 200);
          });
        });
      }
    });
  });
});

server.listen(parseInt(process.argv[2], 10), '127.0.0.1', () => console.log(`Edge server listening on 127.0.0.1:${server.address().port}`));
