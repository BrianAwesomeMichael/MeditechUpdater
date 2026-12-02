<?php
/**
 * updates/index.php   (deploy to J:\htdocs\Meditech\updates\index.php)
 * http://192.168.1.201/Meditech/updates/ : which version of each Meditech program every PC has.
 */
ini_set('display_errors', 'Off');

function rd($p, $d) { $x = file_exists($p) ? json_decode(@file_get_contents($p), true) : null; return is_array($x) ? $x : $d; }
function h($s) { return htmlspecialchars((string)$s, ENT_QUOTES, 'UTF-8'); }

$catalog = array();
foreach ((array)@scandir(__DIR__ . '/apps') as $id) {
    if ($id === '' || $id[0] === '.') continue;
    $l = rd(__DIR__ . "/apps/$id/latest.json", null);
    if (is_array($l) && isset($l['version'])) $catalog[$id] = $l;
}
$clients = array_values(rd(__DIR__ . '/data/clients.json', array()));
usort($clients, function ($a, $b) { return strcasecmp($a['machine'] . $a['user'], $b['machine'] . $b['user']); });

$apps = array_keys($catalog);
foreach ($clients as $c) foreach (array_keys((array)$c['apps']) as $id) if (!in_array($id, $apps, true)) $apps[] = $id;
sort($apps, SORT_NATURAL | SORT_FLAG_CASE);

function ago($iso)
{
    $t = strtotime($iso); if (!$t) return '';
    $s = time() - $t;
    if ($s < 3600) return max(1, (int)($s / 60)) . ' min ago';
    if ($s < 86400 * 2) return (int)($s / 3600) . ' h ago';
    return (int)($s / 86400) . ' days ago';
}
?><!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Meditech Updates</title>
<style>
  :root { --bg:#fff; --fg:#1d1d1f; --muted:#6e6e73; --line:#e5e5ea; --ok:#1a7f37; --old:#b35900; --head:#f5f5f7; }
  @media (prefers-color-scheme: dark) { :root { --bg:#1c1c1e; --fg:#f2f2f7; --muted:#a1a1a6; --line:#3a3a3c; --ok:#4cc26b; --old:#ff9f40; --head:#2c2c2e; } }
  body { margin:0; padding:24px 16px; background:var(--bg); color:var(--fg); font:14px/1.45 -apple-system, "Segoe UI", sans-serif; }
  h1 { font-size:20px; margin:0 0 4px; } h2 { font-size:15px; margin:28px 0 8px; }
  p { color:var(--muted); margin:0 0 12px; }
  .wrap { overflow-x:auto; }
  table { border-collapse:collapse; min-width:100%; }
  th, td { text-align:left; padding:6px 10px; border-bottom:1px solid var(--line); white-space:nowrap; }
  th { background:var(--head); font-weight:600; }
  .ok { color:var(--ok); } .old { color:var(--old); font-weight:600; } .none, .muted { color:var(--muted); }
  code { font-size:12px; }
</style></head><body>
<h1>Meditech Updates</h1>
<p>What each Meditech program reports from each PC. Programs check GitHub for updates when they start and every 6 hours, and report here when they can reach the office network.</p>

<h2>Published</h2>
<div class="wrap"><table>
<tr><th>Program</th><th>Version</th><th>Rollout</th><th>Published</th><th>Notes</th><th>Installer</th></tr>
<?php if (!$catalog): ?><tr><td colspan="6" class="muted">Nothing published yet.</td></tr><?php endif; ?>
<?php foreach ($catalog as $id => $l): $r = isset($l['rollout']) ? $l['rollout'] : 'all'; ?>
<tr><td><?= h($id) ?></td><td><?= h($l['version']) ?></td>
<td><?= h($r) ?><?= $r === 'pilot' ? ': ' . h(implode(', ', (array)$l['pilot'])) : '' ?></td>
<td class="muted"><?= h(isset($l['published']) ? $l['published'] : '') ?></td><td><?= h(isset($l['notes']) ? $l['notes'] : '') ?></td>
<td><a href="apps/<?= rawurlencode($id) ?>/<?= rawurlencode($id) ?>-Setup.exe"><?= h($id) ?>-Setup.exe</a></td></tr>
<?php endforeach; ?>
</table></div>

<h2>PCs (<?= count($clients) ?>)</h2>
<div class="wrap"><table>
<tr><th>PC</th><th>User</th><th>Last check-in</th><?php foreach ($apps as $a): ?><th><?= h($a) ?></th><?php endforeach; ?></tr>
<?php if (!$clients): ?><tr><td colspan="<?= 3 + count($apps) ?>" class="muted">No check-ins yet.</td></tr><?php endif; ?>
<?php foreach ($clients as $c): ?>
<tr><td><?= h($c['machine']) ?></td><td><?= h($c['user']) ?></td><td class="muted" title="<?= h($c['checked_in']) ?>"><?= h(ago($c['checked_in'])) ?></td>
<?php foreach ($apps as $a):
    $v = isset($c['apps'][$a]) ? $c['apps'][$a] : null;
    if ($v === null) { echo '<td class="none">–</td>'; continue; }
    $cls = (isset($catalog[$a]) && version_compare($v, $catalog[$a]['version'], '<')) ? 'old' : 'ok';
    echo '<td class="' . $cls . '">' . h($v) . '</td>';
endforeach; ?></tr>
<?php endforeach; ?>
</table></div>
<p style="margin-top:16px">JSON: <code>api.php?action=clients</code> · <code>api.php?action=catalog</code></p>
</body></html>
