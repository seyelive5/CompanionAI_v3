// 모드 코드의 GUID 가 현재 게임에서 무엇을 가리키는지 확인한다 (게임 업데이트 직후 실행, 수 초).
// 쓰기: node scripts/check-blueprint-guids.js "<게임 폴더>" ["<저장소 루트>"]
// 게임은 삭제한 능력의 GUID 를 전혀 다른 새 능력에 다시 쓰기도 하므로, 존재 여부만이 아니라 이름까지 대조한다.
//   CHANGED = 옛 덤프(CompanionAI_AllAbilities.txt)와 이름이 다름 → 다른 능력이면 등록을 지우거나 고칠 것
//   REMOVED = 덤프에는 있었는데 게임에서 사라짐 / NEVER = 어디에도 없는 죽은 항목 / NODUMP = 덤프에 없던 항목의 현재 이름
const fs = require('fs'), path = require('path');
const game = process.argv[2], repo = process.argv[3] || path.join(__dirname, '..');
if (!game) { console.error('게임 폴더 경로가 필요합니다.'); process.exit(2); }

const entries = JSON.parse(fs.readFileSync(path.join(game, 'Bundles', 'cheatdata.json'), 'utf8')).Entries;
const current = new Map(entries.map(e => [e.Guid, e.Name]));

const dump = new Map();
let block = null;
for (const line of fs.readFileSync(path.join(repo, 'CompanionAI_AllAbilities.txt'), 'utf8').split(/\r?\n/)) {
  let m = /^\s*\[([^\]]+)\]\s*$/.exec(line);
  if (m) block = m[1];
  m = /GUID: ([0-9a-f]{32})/.exec(line);
  if (m && block) dump.set(m[1], block);
}

const used = new Map();
(function walk(dir) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    if (/^(obj|bin|\..*)$/.test(e.name)) continue;
    const p = path.join(dir, e.name);
    if (e.isDirectory()) { walk(p); continue; }
    if (!e.name.endsWith('.cs')) continue;
    fs.readFileSync(p, 'utf8').split('\n').forEach((line, i) => {
      for (const m of line.matchAll(/"([0-9a-f]{32})"/g))
        if (!used.has(m[1])) used.set(m[1], `${path.relative(repo, p)}:${i + 1}`);
    });
  }
})(repo);

const norm = s => s.toLowerCase().replace(/[_\s]/g, '');
const count = {};
for (const [guid, where] of used) {
  const now = current.get(guid), old = dump.get(guid);
  const kind = !now ? (old ? 'REMOVED' : 'NEVER') : !old ? 'NODUMP' : norm(now) !== norm(old) ? 'CHANGED' : 'OK';
  count[kind] = (count[kind] || 0) + 1;
  if (kind !== 'OK') console.log(kind, guid, old || '-', '->', now || '-', where);
}
console.log(`GUID ${used.size}개`, count);
