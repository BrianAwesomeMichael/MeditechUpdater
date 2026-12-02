<?php
/**
 * updates/api.php   (deploy to J:\htdocs\Meditech\updates\api.php)
 *
 * The 201 side of Meditech's program updates. The updates themselves come from GitHub Releases (each program
 * checks them with MeditechUpdater\lib\MeditechUpdate.cs); this only keeps the version page and a download
 * link for new PCs. publish.ps1 writes apps/<AppId>/latest.json and apps/<AppId>/<AppId>-Setup.exe.
 *
 *   GET ?action=checkin&machine=PC&user=name&app=MeditechSync&version=0.2.2
 *        A program reporting its version (when 201 can be reached), for the version page.
 *   GET ?action=clients   Every PC/user's last check-in and program versions.
 *   GET ?action=catalog   Each program's published version and rollout.
 *   GET ?action=check&...  Used by the old separate Meditech Updater (0.1.x) only.
 *
 * apps/<AppId>/latest.json (a copy of the GitHub release's release.json):
 *   { "app": "MeditechSync", "rollout": "all" | "pilot" | "paused", "pilot": ["ART-PC-04", ...],
 *     "version", "file", "size", "sha256", "signature", "args", "notes", "published" }
 *
 * Like the other services on 201 there's no login: it's only reachable on the office LAN / VPN.
 */

ini_set('display_errors', 'Off');
error_reporting(E_ALL);
header('Content-Type: application/json; charset=utf-8');
header('Cache-Control: no-store');

define('UPD_APPS', __DIR__ . DIRECTORY_SEPARATOR . 'apps');
define('UPD_DATA', __DIR__ . DIRECTORY_SEPARATOR . 'data');
if (!is_dir(UPD_DATA)) @mkdir(UPD_DATA, 0777, true);

function upd_out($data, $code = 200)
{
    http_response_code($code);
    echo json_encode($data, JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE);
    exit;
}

function upd_id($s) { return preg_replace('/[^A-Za-z0-9_.\-]/', '', (string)$s); }
function upd_ver($s) { return preg_replace('/[^0-9.]/', '', (string)$s); }
function upd_name($s) { return substr(preg_replace('/[^\w .@\-]/u', '', (string)$s), 0, 64); }

function upd_read($path, $default)
{
    if (!file_exists($path)) return $default;
    $d = json_decode(@file_get_contents($path), true);
    return is_array($d) ? $d : $default;
}

function upd_write($path, $data)
{
    $tmp = $path . '.' . getmypid() . '.tmp';
    if (@file_put_contents($tmp, json_encode($data, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE)) === false) return false;
    if (!@rename($tmp, $path)) { @unlink($tmp); return false; }
    return true;
}

/** Every published program: AppId => latest.json */
function upd_catalog()
{
    $all = array();
    foreach ((array)@scandir(UPD_APPS) as $id) {
        if ($id === '' || $id[0] === '.' || upd_id($id) !== $id) continue;
        $l = upd_read(UPD_APPS . DIRECTORY_SEPARATOR . $id . DIRECTORY_SEPARATOR . 'latest.json', null);
        if (is_array($l) && isset($l['version'], $l['file'], $l['sha256'], $l['signature'], $l['size'])) $all[$id] = $l;
    }
    return $all;
}

function upd_offered($latest, $machine)
{
    $rollout = isset($latest['rollout']) ? $latest['rollout'] : 'all';
    if ($rollout === 'paused') return false;
    if ($rollout !== 'pilot') return true;
    $pilot = array();
    if (isset($latest['pilot']) && is_array($latest['pilot'])) foreach ($latest['pilot'] as $p) $pilot[] = strtolower(trim((string)$p));
    return in_array(strtolower($machine), $pilot, true);
}

$action = isset($_GET['action']) ? $_GET['action'] : '';

// ---------------------------------------------------------------------
if ($action === 'check')
{
    $machine = isset($_GET['machine']) ? upd_name($_GET['machine']) : '';
    $user    = isset($_GET['user']) ? upd_name($_GET['user']) : '';
    if ($machine === '' || $user === '') upd_out(array('ok' => false, 'error' => 'machine and user required'), 400);

    // "AppA:1.2.3;AppB:0.4.0"
    $have = array();
    foreach (explode(';', isset($_GET['apps']) ? (string)$_GET['apps'] : '') as $pair) {
        $bits = explode(':', $pair, 2);
        if (count($bits) !== 2) continue;
        $id = upd_id($bits[0]); $v = upd_ver($bits[1]);
        if ($id !== '' && $v !== '' && count($have) < 50) $have[$id] = $v;
    }

    // Check-in, for the version page.
    $lock = fopen(UPD_DATA . DIRECTORY_SEPARATOR . 'clients.json.lock', 'c');
    if ($lock) flock($lock, LOCK_EX);
    $clients = upd_read(UPD_DATA . DIRECTORY_SEPARATOR . 'clients.json', array());
    $clients[$machine . '|' . $user] = array(
        'machine'    => $machine,
        'user'       => $user,
        'ip'         => isset($_SERVER['REMOTE_ADDR']) ? $_SERVER['REMOTE_ADDR'] : '',
        'checked_in' => date('c'),
        'apps'       => $have,
    );
    upd_write(UPD_DATA . DIRECTORY_SEPARATOR . 'clients.json', $clients);
    if ($lock) { flock($lock, LOCK_UN); fclose($lock); }

    $updates = array();
    foreach (upd_catalog() as $id => $l) {
        if (!isset($have[$id]) || !upd_offered($l, $machine)) continue;
        if (version_compare($l['version'], $have[$id], '<=')) continue;
        $updates[] = array(
            'app'       => $id,
            'version'   => $l['version'],
            'url'       => 'apps/' . rawurlencode($id) . '/' . rawurlencode($l['file']),
            'size'      => $l['size'],
            'sha256'    => $l['sha256'],
            'signature' => $l['signature'],
            'args'      => isset($l['args']) ? $l['args'] : '',
            'notes'     => isset($l['notes']) ? $l['notes'] : '',
        );
    }
    upd_out(array('ok' => true, 'updates' => $updates));
}

// ---------------------------------------------------------------------
// GET ?action=checkin&machine=PC&user=name&app=MeditechSync&version=0.2.2
// Each program checks GitHub for its own updates (lib\MeditechUpdate.cs) and then reports its version here, for
// the version page. Programs a PC/user reported before are kept.
if ($action === 'checkin')
{
    $machine = isset($_GET['machine']) ? upd_name($_GET['machine']) : '';
    $user    = isset($_GET['user']) ? upd_name($_GET['user']) : '';
    $id      = isset($_GET['app']) ? upd_id($_GET['app']) : '';
    $v       = isset($_GET['version']) ? upd_ver($_GET['version']) : '';
    if ($machine === '' || $user === '' || $id === '' || $v === '') upd_out(array('ok' => false, 'error' => 'machine, user, app and version required'), 400);

    $lock = fopen(UPD_DATA . DIRECTORY_SEPARATOR . 'clients.json.lock', 'c');
    if ($lock) flock($lock, LOCK_EX);
    $clients = upd_read(UPD_DATA . DIRECTORY_SEPARATOR . 'clients.json', array());
    $key = $machine . '|' . $user;
    $c = isset($clients[$key]) && is_array($clients[$key]) ? $clients[$key] : array('apps' => array());
    $apps = isset($c['apps']) && is_array($c['apps']) ? $c['apps'] : array();
    $apps[$id] = $v;
    if (count($apps) <= 50) {
        $clients[$key] = array(
            'machine'    => $machine,
            'user'       => $user,
            'ip'         => isset($_SERVER['REMOTE_ADDR']) ? $_SERVER['REMOTE_ADDR'] : '',
            'checked_in' => date('c'),
            'apps'       => $apps,
        );
        upd_write(UPD_DATA . DIRECTORY_SEPARATOR . 'clients.json', $clients);
    }
    if ($lock) { flock($lock, LOCK_UN); fclose($lock); }
    upd_out(array('ok' => true));
}

// ---------------------------------------------------------------------
if ($action === 'clients')
{
    upd_out(array('ok' => true, 'now' => date('c'), 'clients' => array_values(upd_read(UPD_DATA . DIRECTORY_SEPARATOR . 'clients.json', array()))));
}

// ---------------------------------------------------------------------
if ($action === 'catalog')
{
    $out = array();
    foreach (upd_catalog() as $id => $l) {
        $out[] = array(
            'app' => $id, 'version' => $l['version'], 'rollout' => isset($l['rollout']) ? $l['rollout'] : 'all',
            'pilot' => isset($l['pilot']) ? $l['pilot'] : array(), 'notes' => isset($l['notes']) ? $l['notes'] : '',
            'published' => isset($l['published']) ? $l['published'] : '',
            'setup' => 'apps/' . rawurlencode($id) . '/' . rawurlencode($id) . '-Setup.exe',
        );
    }
    upd_out(array('ok' => true, 'apps' => $out));
}

upd_out(array('ok' => false, 'error' => 'unknown action'), 400);
