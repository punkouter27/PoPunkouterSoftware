/**
 * Sends the mesh chosen in Home's "Upload a rigged mesh" form, as multipart/form-data.
 *
 * The browser reads the file and sends it itself. Until 2026-12-15 the file went through .NET first, which reads it in
 * small pieces: fine for a file on the disk, but a Google Drive file that was not downloaded yet took minutes
 * (54 MB: 170 s before the first byte left; a 27 MB one takes 3.5 s this way). It also kept the whole file in memory.
 *
 * XMLHttpRequest, not fetch: only it reports how much has been sent.
 */

let current = null;

/**
 * Resolves with the server's answer; status 0 means no answer came (connection lost, file moved or changed, cancelled),
 * -1 that the input holds no file.
 * @param {HTMLInputElement} input  the file input
 * @param {string} url
 * @param {string} fileField  form field name of the file
 * @param {Object<string, string>} fields  the other form fields
 * @param {object} progress  .NET object; OnUploadProgress(percent) is called once per whole percent
 */
export function send(input, url, fileField, fields, progress) {
    const file = input && input.files && input.files[0];
    if (!file) return Promise.resolve({ status: -1, body: '' });

    const form = new FormData();
    for (const name of Object.keys(fields)) form.append(name, fields[name]);
    form.append(fileField, file, file.name);

    return new Promise((resolve) => {
        const xhr = new XMLHttpRequest();
        let last = -1;
        xhr.upload.onprogress = (e) => {
            if (!e.lengthComputable || !e.total) return;
            const percent = Math.floor((100 * e.loaded) / e.total);
            if (percent === last) return;
            last = percent;
            progress.invokeMethodAsync('OnUploadProgress', percent).catch(() => { /* the form was closed */ });
        };
        xhr.onloadend = () => {
            if (current === xhr) current = null;
            resolve({ status: xhr.status, body: xhr.status ? xhr.responseText : '' });
        };
        xhr.open('POST', url);
        // The server's same-origin check (Api/Host/ManagementActionFilter.cs); other calls get it in ManagementRequestHandler.
        xhr.setRequestHeader('X-Management-Request', '1');
        current = xhr;
        xhr.send(form);
    });
}

/** Stops the upload that is under way, if any (the form was closed). */
export function cancel() {
    if (current) current.abort();
}
