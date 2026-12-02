import http from 'node:http';
import { readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';

const [directory, readyPath] = process.argv.slice(2);
const files = new Map(await Promise.all(['low', 'high'].map(async name => [name, await readFile(join(directory, `${name}.wav`))])));
const page = `<!doctype html>
<meta charset="utf-8">
<title>Rifflo Edge audio attribution test</title>
<button data-track="low">Play 200 Hz</button>
<button data-track="high">Play 6000 Hz</button>
<button id="stop">Stop playback</button>
<audio loop></audio>
<script>
const params = new URLSearchParams(location.search);
const audio = document.querySelector('audio');
audio.volume = Number(params.get('volume'));
navigator.mediaSession.setActionHandler('play', () => audio.play());
navigator.mediaSession.setActionHandler('pause', () => audio.pause());
audio.addEventListener('play', () => { navigator.mediaSession.playbackState = 'playing'; });
audio.addEventListener('pause', () => { navigator.mediaSession.playbackState = 'paused'; });
for (const button of document.querySelectorAll('[data-track]')) {
    button.onclick = () => {
        const track = button.dataset.track;
        audio.src = '/' + track + '.wav';
        navigator.mediaSession.metadata = new MediaMetadata({
            title: params.get('trial') + (track === 'low' ? ' 200 Hz' : ' 6000 Hz'),
            artist: 'Rifflo controlled playback',
        });
        audio.play().catch(error => { document.body.dataset.error = error.message; });
    };
}
document.querySelector('#stop').onclick = () => { audio.pause(); audio.removeAttribute('src'); audio.load(); };
</script>`;

const server = http.createServer((request, response) => {
    const pathname = new URL(request.url, 'http://127.0.0.1').pathname;
    if (pathname === '/player.html') {
        response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' });
        response.end(page);
        return;
    }
    const audio = files.get(pathname.slice(1, -4));
    if (!pathname.endsWith('.wav') || !audio) {
        response.writeHead(404).end();
        return;
    }

    const headers = { 'Content-Type': 'audio/wav', 'Accept-Ranges': 'bytes', 'Cache-Control': 'no-store' };
    const range = /^bytes=(\d+)-(\d*)$/.exec(request.headers.range || '');
    if (!range) {
        response.writeHead(200, { ...headers, 'Content-Length': audio.length }).end(audio);
        return;
    }
    const start = Number(range[1]);
    const end = range[2] ? Math.min(Number(range[2]), audio.length - 1) : audio.length - 1;
    if (start > end) {
        response.writeHead(416, { 'Content-Range': `bytes */${audio.length}` }).end();
        return;
    }
    response.writeHead(206, {
        ...headers,
        'Content-Length': end - start + 1,
        'Content-Range': `bytes ${start}-${end}/${audio.length}`,
    }).end(audio.subarray(start, end + 1));
});
server.listen(0, '127.0.0.1', async () => {
    await writeFile(readyPath, String(server.address().port));
});
