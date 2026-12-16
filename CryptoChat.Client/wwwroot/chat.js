const byId = id => document.getElementById(id);
const algs = ['Camellia', 'RC5'];
const modes = ['ECB', 'CBC', 'PCBC', 'CFB', 'OFB', 'CTR', 'Random Delta'];
const paddings = ['Zeros', 'ANSI X.923', 'PKCS7', 'ISO 10126'];
const imageTypes = ['image/png', 'image/jpeg', 'image/gif', 'image/webp', 'image/bmp'];
const localHeaders = { 'X-Chat-Client': '1' };
const deliveryLabels = {
    pending: 'Ожидает доставки',
    delivered: 'Доставлено',
    undelivered: 'Не доставлено',
    error: 'Ошибка доставки'
};

let login = null;
let selected = null;
let rooms = [];
let paused = false;
let refreshing = false;
let sendRequest = null;
let activeSend = null;
let cancellingSend = false;
let progressReady = false;
let changingReceive = false;
let sendLimits;
let receiving = false;
let receiveController = null;
let receiveError = '';
let historyGeneration = 0;
let messageSignature = '';
let previewRequests = new AbortController();
const previewUrls = [];

async function api(path, method = 'GET', body, options = {}) {
    const headers = { ...localHeaders, ...options.headers };
    if (body !== undefined && !options.raw) {
        headers['Content-Type'] = 'application/json';
        body = JSON.stringify(body);
    }
    const response = await fetch('/local' + path, { method, headers, body, signal: options.signal });
    if (!response.ok) {
        const error = await response.json().catch(() => ({}));
        throw new Error(error.error || 'Ошибка HTTP ' + response.status);
    }
    if (response.status === 204) return null;
    return response.json();
}

function notice(text = '', error = false) {
    const element = byId('notice');
    element.textContent = text;
    element.classList.toggle('error', error);
}

function action(fn) {
    return async event => {
        event?.preventDefault();
        try { await fn(event); }
        catch (error) { notice(error.message, true); }
    };
}

function button(label, fn) {
    const element = document.createElement('button');
    element.type = 'button';
    element.textContent = label;
    element.addEventListener('click', action(fn));
    return element;
}

function setLogin(value) {
    login = value;
    selected = null;
    rooms = [];
    paused = false;
    activeSend = null;
    progressReady = false;
    messageSignature = '';
    receiveError = '';
    historyGeneration++;
    receiveController?.abort();
    clearPreviews();
    byId('account').hidden = !value;
    byId('workspace').hidden = !value;
    byId('auth').hidden = Boolean(value);
    byId('conversation').hidden = true;
    byId('login-label').textContent = value || '';
    byId('messages').replaceChildren();
}

function roomPath(id = selected) {
    return '/rooms/' + id;
}

function currentRoom() {
    return rooms.find(room => room.id === selected);
}

function ownConnection(room) {
    return room.alice === login ? room.aliceOnline : room.bobOnline;
}

function peerName(room) {
    return room.alice === login ? room.bob : room.alice;
}

function renderRoom() {
    const room = currentRoom();
    byId('conversation').hidden = !room;
    if (!room) return;
    byId('room-title').textContent = peerName(room);
    const status = room.closed ? 'Закрыт' : room.ready ? 'Оба подключены' :
        ownConnection(room) ? 'Ожидание собеседника' : 'Ты не подключён';
    const settings = room.settings;
    byId('room-status').textContent = [status, algs[settings.algorithm], modes[settings.mode],
        paddings[settings.padding]].join(' · ');
    byId('connect').disabled = room.closed || ownConnection(room);
    byId('disconnect').disabled = room.closed || !ownConnection(room);
    byId('disconnect-both').disabled = room.closed || !(room.aliceOnline || room.bobOnline);
    byId('close-room').disabled = room.closed;
    updateSendForm();
    byId('cancel-send').disabled = cancellingSend || (!sendRequest && !activeSend);
    renderReceiveControls(room);
}

function renderReceiveControls(room) {
    const disabled = changingReceive || room.closed || !ownConnection(room);
    byId('cancel-receive').disabled = disabled;
    byId('pause-receive').disabled = disabled;
    byId('pause-receive').textContent = paused ? 'Возобновить приём' : 'Приостановить приём';
}

function renderContacts(contacts) {
    const labels = { accepted: 'в контактах', incoming: 'входящий запрос', outgoing: 'запрос отправлен' };
    byId('contacts').replaceChildren(...contacts.map(contact => {
        const item = document.createElement('li');
        const title = document.createElement('span');
        title.textContent = contact.login + ' · ' + labels[contact.status];
        item.append(title);
        const path = '/contacts/' + encodeURIComponent(contact.login);
        const controls = document.createElement('div');
        controls.className = 'row';
        if (contact.status === 'incoming') {
            for (const [label, accept] of [['Принять', true], ['Отклонить', false]])
                controls.append(button(label, async () => { await api(path, 'PUT', { accept }); await refresh(); }));
        }
        if (contact.status === 'accepted')
            controls.append(button('Удалить', async () => { await api(path, 'DELETE'); await refresh(); }));
        item.append(controls);
        return item;
    }));

    const select = byId('create-room').elements.peer;
    const value = select.value;
    select.replaceChildren(new Option('Выбери контакт', ''),
        ...contacts.filter(x => x.status === 'accepted').map(x => new Option(x.login, x.login)));
    if ([...select.options].some(option => option.value === value)) select.value = value;
}

async function refresh() {
    if (!login || refreshing) return;
    refreshing = true;
    const account = login;
    try {
        const [contacts, list] = await Promise.all([api('/contacts'), api('/rooms')]);
        if (login !== account) return;
        rooms = list;
        const previousRoom = !selected && sessionStorage.getItem('CryptoChat:lastRoom:' + login);
        const restoredRoom = previousRoom && rooms.some(room => room.id === previousRoom);
        if (restoredRoom) {
            selected = previousRoom;
            messageSignature = '';
        }
        renderContacts(contacts);
        byId('rooms').replaceChildren(...list.map(room => {
            const item = document.createElement('li');
            const control = button(peerName(room) + (room.closed ? ' · закрыт' : room.ready ? ' · активен' : ''),
                () => selectRoom(room.id));
            if (room.id === selected) control.setAttribute('aria-current', 'true');
            item.append(control);
            return item;
        }));
        renderRoom();
        if (restoredRoom) await Promise.all([loadHistory(), loadProgress()]);
    } finally { refreshing = false; }
}

async function selectRoom(id) {
    if (selected !== id) {
        selected = id;
        sessionStorage.setItem('CryptoChat:lastRoom:' + login, id);
        paused = false;
        messageSignature = '';
        historyGeneration++;
        clearPreviews();
        byId('messages').replaceChildren();
    }
    renderRoom();
    await Promise.all([loadHistory(), loadProgress()]);
    await refresh();
}

async function loadHistory() {
    const id = selected;
    if (!id) return;
    const generation = ++historyGeneration;
    const entries = await api(roomPath(id) + '/history');
    if (generation !== historyGeneration || id !== selected) return;
    const signature = entries.map(e => [e.id, e.outgoing, e.delivery].join(':')).join(',');
    if (signature === messageSignature) return;
    messageSignature = signature;
    const list = byId('messages');
    clearPreviews();
    list.replaceChildren(...entries.map(entry => renderMessage(id, entry)));
    list.scrollTop = list.scrollHeight;
}

function renderMessage(roomId, entry) {
    const item = document.createElement('li');
    if (entry.outgoing) item.className = 'outgoing';
    const title = document.createElement('small');
    title.textContent = (entry.outgoing ? 'Ты' : 'Собеседник') + ' · ' + new Date(entry.created).toLocaleString();
    if (entry.outgoing && Object.hasOwn(deliveryLabels, entry.delivery)) {
        const status = document.createElement('span');
        status.className = 'delivery delivery-' + entry.delivery;
        status.textContent = '· ' + deliveryLabels[entry.delivery];
        title.append(status);
    }
    item.append(title);

    if (entry.text) {
        const content = document.createElement('p');
        content.className = 'message-text';
        content.textContent = entry.text;
        item.append(content);
    }
    if (entry.kind === 'text') return item;

    const path = roomPath(roomId) + '/history/' + entry.id + '?outgoing=' + entry.outgoing;
    const nativePath = '/download/' + roomId + '/' + entry.id + '?outgoing=' + entry.outgoing;
    const file = document.createElement('div');
    file.textContent = entry.name + ' · ' + entry.size.toLocaleString() + ' Б';
    item.append(file);
    const mime = (entry.mime || '').split(';')[0].trim().toLowerCase();
    if (imageTypes.includes(mime) || /\.(png|jpe?g|gif|webp|bmp)$/i.test(entry.name))
        item.append(imagePreview(roomId, entry));
    item.append(button('Сохранить', async () => {
        if (window.showSaveFilePicker) {
            let handle;
            try { handle = await window.showSaveFilePicker({ suggestedName: entry.name }); }
            catch (error) { if (error.name === 'AbortError') return; throw error; }
            const response = await fetch('/local' + path, { headers: localHeaders });
            if (!response.ok || !response.body) throw new Error('Файл недоступен.');
            const stream = await handle.createWritable();
            await response.body.pipeTo(stream);
        } else {
            const anchor = document.createElement('a');
            anchor.href = nativePath;
            anchor.download = entry.name;
            anchor.click();
        }
    }));
    return item;
}

function clearPreviews() {
    previewRequests.abort();
    previewRequests = new AbortController();
    for (const url of previewUrls) URL.revokeObjectURL(url);
    previewUrls.length = 0;
}

function imagePreview(roomId, entry) {
    const image = document.createElement('img');
    image.alt = entry.name;
    const signal = previewRequests.signal;
    const unavailable = () => {
        if (signal.aborted || !image.isConnected) return;
        const note = document.createElement('small');
        note.textContent = 'Предпросмотр недоступен';
        image.replaceWith(note);
    };
    image.addEventListener('error', unavailable, { once: true });

    const path = roomPath(roomId) + '/history/' + entry.id + '/preview?outgoing=' + entry.outgoing;
    fetch('/local' + path, { headers: localHeaders, signal })
        .then(response => {
            if (!response.ok) throw new Error('Предпросмотр недоступен.');
            return response.blob();
        })
        .then(blob => {
            if (signal.aborted || !image.isConnected) return;
            const url = URL.createObjectURL(blob);
            previewUrls.push(url);
            image.src = url;
        })
        .catch(unavailable);
    return image;
}

async function receive() {
    const room = currentRoom();
    if (!login || !room || !ownConnection(room) || room.closed || paused || changingReceive || receiving) return;
    receiving = true;
    receiveController = new AbortController();
    try {
        const result = await api(roomPath(room.id) + '/receive', 'POST', undefined, { signal: receiveController.signal });
        if (selected === room.id && result.hasFragment && receiveError) {
            if (byId('notice').textContent === receiveError) notice();
            receiveError = '';
        }
        if (result.changed && selected === room.id) await loadHistory();
        if (result.hasFragment && selected === room.id) setTimeout(receive, 0);
    } catch (error) {
        if (error.name !== 'AbortError' && selected === room.id) {
            receiveError = error.message;
            notice(receiveError, true);
        }
    } finally {
        receiveController = null;
        receiving = false;
    }
}

function renderProgress(prefix, progress) {
    const bar = byId(prefix + '-progress');
    bar.max = progress.total || 1;
    bar.value = progress.done;
    byId(prefix + '-stage').textContent = progress.total
        ? progress.stage + ' ' + progress.done + '/' + progress.total
        : progress.stage;
}

byId('auth').addEventListener('submit', action(async event => {
    const credentials = Object.fromEntries(new FormData(event.currentTarget));
    if (event.submitter.id === 'register') {
        await api('/register', 'POST', credentials);
        notice('Аккаунт создан. Теперь войди.');
        return;
    }
    const user = await api('/login', 'POST', credentials);
    event.target.reset();
    setLogin(user.login);
    notice();
    await refresh();
}));
byId('logout').addEventListener('click', action(async () => {
    await api('/logout', 'POST');
    setLogin(null);
    notice();
}));
byId('invite').addEventListener('submit', action(async event => {
    await api('/contacts', 'POST', Object.fromEntries(new FormData(event.currentTarget)));
    event.target.reset();
    notice('Запрос отправлен.');
    await refresh();
}));
byId('create-room').addEventListener('submit', action(async event => {
    const form = Object.fromEntries(new FormData(event.currentTarget));
    const room = await api('/rooms', 'POST', {
        peer: form.peer, settings: { algorithm: Number(form.algorithm), mode: Number(form.mode), padding: Number(form.padding) }
    });
    await refresh();
    await selectRoom(room.id);
}));
byId('connect').addEventListener('click', action(async () => {
    await api(roomPath() + '/connection', 'PUT');
    paused = false;
    await refresh();
}));
byId('disconnect').addEventListener('click', action(async () => {
    await api(roomPath() + '/connection', 'DELETE');
    await refresh();
}));
byId('disconnect-both').addEventListener('click', action(async () => {
    await api(roomPath() + '/connection?both=true', 'DELETE');
    await refresh();
}));
byId('close-room').addEventListener('click', action(async () => {
    await api(roomPath(), 'DELETE');
    await refresh();
}));
async function changeReceive(actionName) {
    const room = currentRoom();
    if (!room || changingReceive) return;

    changingReceive = true;
    renderReceiveControls(room);
    try {
        await api(roomPath(room.id) + '/receive/' + actionName, 'POST');
    } finally {
        changingReceive = false;
        await loadProgress();
    }
}

byId('cancel-receive').addEventListener('click', action(() => changeReceive('cancel')));
byId('pause-receive').addEventListener('click', action(() => changeReceive(paused ? 'resume' : 'pause')));
function updateSendForm() {
    const { text: textInput, file: fileInput } = byId('send').elements;
    const removeAttachment = byId('remove-attachment');
    removeAttachment.hidden = fileInput.files.length === 0;
    removeAttachment.disabled = Boolean(sendRequest);
    if (!sendLimits) return false;
    let length = 0;
    for (const character of textInput.value) length++;

    const maxLength = sendLimits.maxTextCharacters;
    const tooLong = length > maxLength;
    const counter = byId('message-length');
    const label = `${length.toLocaleString('ru-RU')} / ${maxLength.toLocaleString('ru-RU')} символов`;
    counter.textContent = tooLong ? label + ' — превышен лимит' : label;
    textInput.setAttribute('aria-invalid', String(tooLong));
    byId('send-message').disabled = !progressReady || cancellingSend ||
        Boolean(sendRequest || activeSend) || !currentRoom()?.ready || tooLong;

    return !tooLong;
}

function checkFileSize(fileInput) {
    const file = fileInput.files[0];
    if (!file || file.size <= sendLimits.maxFileBytes) return true;

    fileInput.value = '';
    updateSendForm();
    notice('Файл не прикреплён. Максимальный размер — 8 ГиБ.', true);
    return false;
}

byId('send').elements.text.addEventListener('input', updateSendForm);
byId('send').elements.file.addEventListener('change', event => {
    if (checkFileSize(event.currentTarget)) updateSendForm();
});
byId('remove-attachment').addEventListener('click', () => {
    const fileInput = byId('send').elements.file;
    fileInput.value = '';
    updateSendForm();
    fileInput.focus();
});
byId('cancel-send').addEventListener('click', action(async () => {
    const transfer = sendRequest?.id ?? activeSend;
    if (!transfer || cancellingSend) return;

    cancellingSend = true;
    renderRoom();
    try {
        sendRequest?.controller.abort();
        await api('/send/cancel?transfer=' + transfer, 'POST');
        await loadProgress();
    } finally {
        cancellingSend = false;
        renderRoom();
    }
}));
byId('send').addEventListener('submit', action(async event => {
    const form = event.currentTarget;
    const file = form.elements.file.files[0];
    const text = form.elements.text.value;
    if (!file && !text.trim()) { notice('Введи сообщение или выбери файл.'); return; }
    if (!progressReady || cancellingSend || sendRequest || activeSend) return;
    if (!checkFileSize(form.elements.file)) return;
    if (!updateSendForm()) {
        notice('Сократи текст до 65 536 символов.', true);
        return;
    }

    const id = selected;
    const request = { id: crypto.randomUUID(), controller: new AbortController() };
    sendRequest = request;
    notice();
    renderRoom();
    const caption = file ? new TextEncoder().encode(text) : null;
    try {
        const headers = { 'X-Chat-Transfer': request.id, 'Content-Type': 'text/plain; charset=utf-8' };
        if (file) {
            headers['X-Chat-Kind'] = 'file';
            headers['X-Chat-Name'] = encodeURIComponent(file.name);
            headers['X-Chat-Caption-Length'] = String(caption.byteLength);
            headers['Content-Type'] = file.type || 'application/octet-stream';
        }
        await api(roomPath(id) + '/send', 'POST', file ? new Blob([caption, file]) : text, {
            raw: true, headers, signal: request.controller.signal
        });
        form.reset();
    } catch (error) {
        if (error.name !== 'AbortError') throw error;
    } finally {
        sendRequest = null;
        renderRoom();
        if (id === selected) await loadHistory().catch(() => {});
    }
}));

setInterval(() => {
    refresh().catch(error => notice(error.message, true));
    if (selected) loadHistory().catch(error => notice(error.message, true));
}, 2300);
setInterval(() => receive().catch(error => notice(error.message, true)), 150);
async function loadProgress() {
    const room = currentRoom();
    if (!login || !room) return;

    const progress = await api('/progress?room=' + room.id);
    if (selected !== room.id) return;
    activeSend = progress.activeSend;
    progressReady = true;
    if (!changingReceive) paused = progress.paused;
    renderProgress('send', progress.send);
    renderProgress('receive', progress.receive);
    updateSendForm();
    byId('cancel-send').disabled = cancellingSend || (!sendRequest && !activeSend);
    renderReceiveControls(room);
}

setInterval(() => loadProgress().catch(error => notice(error.message, true)), 350);
api('/session').then(session => {
    sendLimits = session;
    byId('attachment-limit').textContent = 'До 8 ГиБ на файл';
    setLogin(session.login);
    updateSendForm();
    return refresh();
}).catch(error => notice(error.message, true));
