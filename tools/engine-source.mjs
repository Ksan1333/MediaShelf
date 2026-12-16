// 生成エンジン（engine/）の道具。tools/build-engine.ps1・publish-local.ps1・release.ps1 から使う。
//   node tools/engine-source.mjs stamp           … 今の engine/ の中身の印を lib/engine/source.txt に書く
//   node tools/engine-source.mjs check           … lib/engine の exe が、今の engine/ から作ったものか（違えば終了コード 1）
//   node tools/engine-source.mjs notices <file>  … exe に入っている部品（crate）のライセンスの文をまとめて書く
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)))
const lib = path.join(root, 'lib', 'engine')
const run = (exe, args, cwd = root) => execFileSync(exe, args, { cwd, encoding: 'utf8', maxBuffer: 1 << 28 })
const hash = data => createHash('sha256').update(data).digest('hex')

/** git が見ている engine/ のファイル（まだコミットしていないものも）の名前と中身の印。改行の違いは見ない。 */
function sourceStamp() {
  const files = [...new Set(run('git', ['ls-files', '-z', '-co', '--exclude-standard', 'engine']).split('\0').filter(Boolean))].sort()
  const all = createHash('sha256')
  for (const f of files) {
    const full = path.join(root, f)
    if (fs.existsSync(full)) all.update(f + '\0' + hash(fs.readFileSync(full, 'latin1').replaceAll('\r\n', '\n')) + '\n')
  }
  return all.digest('hex')
}

const stamp = () => `${sourceStamp()}\n${hash(fs.readFileSync(path.join(lib, 'kiln-engine.exe')))}\n`

function notices(to) {
  const target = 'x86_64-pc-windows-msvc'
  const tree = run('cargo', ['tree', '--locked', '--prefix', 'none', '--edges', 'normal', '--target', target, '--format', '{p}'], path.join(root, 'engine'))
  const used = new Set(tree.split(/\r?\n/).map(l => l.match(/^(\S+) v(\S+)/)).filter(Boolean).map(m => `${m[1]} ${m[2]}`))
  const meta = JSON.parse(run('cargo', ['metadata', '--locked', '--format-version', '1', '--filter-platform', target], path.join(root, 'engine')))
  const crates = meta.packages.filter(p => p.source && used.has(`${p.name} ${p.version}`)).sort((a, b) => a.name.localeCompare(b.name, 'en'))
  const texts = new Map()
  const list = []
  for (const p of crates) {
    const dir = path.dirname(p.manifest_path)
    const files = fs.readdirSync(dir).filter(f => /^(licen[sc]e|copying|notice|unlicense|copyright)/i.test(f) && fs.statSync(path.join(dir, f)).isFile())
    list.push(`${p.name} ${p.version}  ${p.license ?? '（ファイルを参照）'}  ${p.repository ?? ''}${files.length ? '' : '  ※ 文はパッケージに入っていない'}`.trimEnd())
    for (const f of files) {
      const text = fs.readFileSync(path.join(dir, f), 'utf8').replaceAll('\r\n', '\n').trim()
      const key = hash(text.replace(/\s+/g, ' '))
      if (!texts.has(key)) texts.set(key, { text, names: [] })
      const names = texts.get(key).names
      if (!names.includes(p.name)) names.push(p.name)
    }
  }
  const line = '='.repeat(78)
  fs.writeFileSync(to, ['MediaShelf の生成エンジン（kiln-engine.exe）に入っている第三者の部品', '', ...list, '',
    ...[...texts.values()].flatMap(t => [line, t.names.join(', '), line, '', t.text, ''])].join('\r\n').replace(/\r?\n/g, '\r\n'))
  console.log(`部品 ${crates.length}、ライセンスの文 ${texts.size}`)
}

const [what, to] = process.argv.slice(2)
if (what === 'stamp') fs.writeFileSync(path.join(lib, 'source.txt'), stamp())
else if (what === 'check') {
  const file = path.join(lib, 'source.txt')
  if (!fs.existsSync(file) || fs.readFileSync(file, 'utf8') !== stamp()) process.exit(1)
} else if (what === 'notices' && to) notices(to)
else process.exit(2)
