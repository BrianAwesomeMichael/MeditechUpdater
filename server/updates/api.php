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
 *   PUT  ?action=upload&app=MeditechSync     Body: the installer. publish.ps1 sends it this way, so publishing
 *        works from any PC on the LAN / VPN, not only one that has J:. Kept aside (data/incoming/) until a signed
 *        release.json for it arrives; returns its sha256.
 *   POST ?action=publish                      Body: release.json. Checked against the signing key (the same
 *        check every PC makes), then becomes apps/<AppId>/latest.json, and the uploaded installer with that
 *        sha256 becomes apps/<AppId>/<AppId>-Setup.exe. Without a new installer only the same version's
 *        rollout / pilot / notes can change.
 *
 * Uploads need no password: nothing is published unless it carries a valid signature from the signing key,
 * and a version older than the one already here is refused. data/publish.log lists every publish and refusal.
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

// ---------------------------------------------------------------------
// Signing: the same key and payload as UpdateSigning in lib\MeditechUpdate.cs.
define('UPD_PUBLIC_KEY', "-----BEGIN PUBLIC KEY-----\nMFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE1KF6QTq/7lI5DysOpJkOyZRTY3L5kex9NsTR6T6AQI8vQC7FADhoS1Jy5C6nig1MIWMB9VEN2FLzXda6v71zPw==\n-----END PUBLIC KEY-----\n");
define('UPD_INCOMING', UPD_DATA . DIRECTORY_SEPARATOR . 'incoming');
define('UPD_MAX_INSTALLER', 1024 * 1048576);   // one upload
define('UPD_MAX_INCOMING', 2048 * 1048576);    // everything waiting in data/incoming
define('UPD_INCOMING_HOURS', 2);               // uploads never published are deleted after this

/** .NET signs ECDSA as r||s (64 bytes); OpenSSL wants DER. */
function upd_der($raw)
{
    if (strlen($raw) !== 64) return false;
    $int = function ($b) {
        $b = ltrim($b, "\x00");
        if ($b === '' || (ord($b[0]) & 0x80)) $b = "\x00" . $b;
        return "\x02" . chr(strlen($b)) . $b;
    };
    $seq = $int(substr($raw, 0, 32)) . $int(substr($raw, 32, 32));
    return "\x30" . chr(strlen($seq)) . $seq;
}

function upd_verify($app, $version, $sha, $signatureB64)
{
    $der = upd_der((string)base64_decode((string)$signatureB64, true));
    if ($der === false) return false;
    return openssl_verify("$app|windows|$version|$sha", $der, UPD_PUBLIC_KEY, OPENSSL_ALGO_SHA256) === 1;
}

/** Deletes uploads that were never published; returns how much is still waiting. */
function upd_incoming_tidy()
{
    if (!is_dir(UPD_INCOMING)) @mkdir(UPD_INCOMING, 0777, true);
    $total = 0;
    foreach ((array)@scandir(UPD_INCOMING) as $f) {
        $p = UPD_INCOMING . DIRECTORY_SEPARATOR . $f;
        if (!is_file($p)) continue;
        if (filemtime($p) < time() - UPD_INCOMING_HOURS * 3600) { @unlink($p); continue; }
        $total += filesize($p);
    }
    return $total;
}

function upd_log($line)
{
    @file_put_contents(UPD_DATA . DIRECTORY_SEPARATOR . 'publish.log',
        date('c') . ' ' . (isset($_SERVER['REMOTE_ADDR']) ? $_SERVER['REMOTE_ADDR'] : '-') . ' ' . $line . "\n", FILE_APPEND | LOCK_EX);
}

$action = isset($_GET['action']) ? $_GET['action'] : '';

// ---------------------------------------------------------------------
// PUT ?action=upload&app=MeditechSync, body = the installer.
if ($action === 'upload')
{
    if ($_SERVER['REQUEST_METHOD'] !== 'PUT') upd_out(array('ok' => false, 'error' => 'use PUT'), 405);
    $id = isset($_GET['app']) ? upd_id($_GET['app']) : '';
    if ($id === '' || $id !== (string)$_GET['app']) upd_out(array('ok' => false, 'error' => 'app required'), 400);

    $len = isset($_SERVER['CONTENT_LENGTH']) ? (float)$_SERVER['CONTENT_LENGTH'] : -1;
    if ($len > UPD_MAX_INSTALLER) upd_out(array('ok' => false, 'error' => 'installer too big'), 413);
    if (upd_incoming_tidy() + max(0, $len) > UPD_MAX_INCOMING) upd_out(array('ok' => false, 'error' => 'too many uploads waiting; try again later'), 503);

    @set_time_limit(0);
    $part = UPD_INCOMING . DIRECTORY_SEPARATOR . $id . '-' . bin2hex(random_bytes(8)) . '.part';
    $in = fopen('php://input', 'rb');
    $out = @fopen($part, 'wb');
    if (!$in || !$out) upd_out(array('ok' => false, 'error' => 'could not store the upload'), 500);

    $hash = hash_init('sha256');
    $size = 0;
    while (!feof($in)) {
        $chunk = fread($in, 1048576);
        if ($chunk === false || $chunk === '') break;
        $size += strlen($chunk);
        if ($size > UPD_MAX_INSTALLER) { fclose($out); @unlink($part); upd_out(array('ok' => false, 'error' => 'installer too big'), 413); }
        hash_update($hash, $chunk);
        fwrite($out, $chunk);
    }
    fclose($in); fclose($out);

    if ($size === 0 || ($len >= 0 && $size != $len)) { @unlink($part); upd_out(array('ok' => false, 'error' => 'upload incomplete'), 400); }

    $sha = hash_final($hash);
    $dest = UPD_INCOMING . DIRECTORY_SEPARATOR . $id . '-' . $sha . '.exe';
    if (!@rename($part, $dest)) { @unlink($part); upd_out(array('ok' => false, 'error' => 'could not store the upload'), 500); }
    upd_out(array('ok' => true, 'app' => $id, 'sha256' => $sha, 'size' => $size));
}

// ---------------------------------------------------------------------
// POST ?action=publish, body = release.json.
if ($action === 'publish')
{
    if ($_SERVER['REQUEST_METHOD'] !== 'POST') upd_out(array('ok' => false, 'error' => 'use POST'), 405);
    $m = json_decode((string)file_get_contents('php://input', false, null, 0, 65536), true);
    if (!is_array($m)) upd_out(array('ok' => false, 'error' => 'body must be release.json'), 400);

    $id  = isset($m['app']) ? upd_id($m['app']) : '';
    $ver = isset($m['version']) ? (string)$m['version'] : '';
    $sha = isset($m['sha256']) ? strtolower((string)$m['sha256']) : '';
    $sig = isset($m['signature']) ? (string)$m['signature'] : '';
    if ($id === '' || $id !== (string)$m['app']) upd_out(array('ok' => false, 'error' => 'bad app'), 400);
    if (!preg_match('/^\d{1,9}\.\d{1,9}\.\d{1,9}$/', $ver)) upd_out(array('ok' => false, 'error' => 'bad version'), 400);
    if (!preg_match('/^[0-9a-f]{64}$/', $sha)) upd_out(array('ok' => false, 'error' => 'bad sha256'), 400);
    if (!upd_verify($id, $ver, $sha, $sig)) { upd_log("REFUSED $id $ver: bad signature"); upd_out(array('ok' => false, 'error' => 'signature does not verify with the signing key'), 403); }

    $rollout = isset($m['rollout']) && in_array($m['rollout'], array('all', 'pilot', 'paused'), true) ? $m['rollout'] : 'all';
    $pilot = array();
    if (isset($m['pilot']) && is_array($m['pilot'])) foreach (array_slice($m['pilot'], 0, 200) as $p) { $p = upd_name($p); if ($p !== '') $pilot[] = $p; }

    $dir = UPD_APPS . DIRECTORY_SEPARATOR . $id;
    $stable = $dir . DIRECTORY_SEPARATOR . $id . '-Setup.exe';
    $upload = UPD_INCOMING . DIRECTORY_SEPARATOR . $id . '-' . $sha . '.exe';

    $lock = fopen(UPD_DATA . DIRECTORY_SEPARATOR . 'publish.lock', 'c');
    if ($lock) flock($lock, LOCK_EX);

    $fail = function ($code, $msg) use ($lock, $id, $ver) {
        if ($lock) { flock($lock, LOCK_UN); fclose($lock); }
        upd_log("REFUSED $id $ver: $msg");
        upd_out(array('ok' => false, 'error' => $msg), $code);
    };

    $cur = upd_read($dir . DIRECTORY_SEPARATOR . 'latest.json', null);
    $curVer = is_array($cur) && isset($cur['version']) ? (string)$cur['version'] : '';
    $curSha = is_array($cur) && isset($cur['sha256']) ? strtolower((string)$cur['sha256']) : '';

    if ($curVer !== '' && version_compare($ver, $curVer, '<')) $fail(409, "$id $curVer is already here; $ver is older");
    if ($curVer !== '' && version_compare($ver, $curVer, '==') && $curSha !== '' && $curSha !== $sha) $fail(409, "$id $ver is already here with a different installer");

    $sameRelease = ($curVer !== '' && version_compare($ver, $curVer, '==') && $curSha === $sha);
    $haveUpload = is_file($upload);
    if (!$haveUpload && !$sameRelease) $fail(409, 'upload the installer first (PUT ?action=upload)');
    if ($haveUpload && isset($m['size']) && filesize($upload) != (float)$m['size']) $fail(400, 'the uploaded installer is not the size release.json says');

    if (!is_dir($dir)) @mkdir($dir, 0777, true);
    if ($haveUpload) {
        if (!@rename($upload, $stable)) $fail(500, 'could not put the installer in place');
        foreach ((array)@glob($dir . DIRECTORY_SEPARATOR . $id . '-*-Setup.exe') as $old) @unlink($old);   // left by the old 201 updater
    }

    $latest = array(
        'app'       => $id,
        'version'   => $ver,
        'file'      => $id . '-Setup.exe',
        'size'      => isset($m['size']) ? (int)$m['size'] : (is_file($stable) ? filesize($stable) : 0),
        'sha256'    => $sha,
        'signature' => $sig,
        'args'      => isset($m['args']) ? substr((string)$m['args'], 0, 200) : '',
        'rollout'   => $rollout,
        'pilot'     => $pilot,
        'notes'     => isset($m['notes']) ? substr((string)$m['notes'], 0, 2000) : '',
        'published' => isset($m['published']) ? substr(preg_replace('/[^0-9T:\-+.Z]/', '', (string)$m['published']), 0, 40) : date('c'),
    );
    $ok = upd_write($dir . DIRECTORY_SEPARATOR . 'latest.json', $latest);
    if ($lock) { flock($lock, LOCK_UN); fclose($lock); }
    if (!$ok) upd_out(array('ok' => false, 'error' => 'could not write latest.json'), 500);

    upd_log("published $id $ver" . ($haveUpload ? ' with installer' : '') . " rollout=$rollout");
    upd_out(array('ok' => true, 'app' => $id, 'version' => $ver, 'installer' => $haveUpload, 'rollout' => $rollout));
}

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
