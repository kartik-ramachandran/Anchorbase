# Storage: resumable uploads and image transformations

Two parts of storage that work like Supabase Storage: uploads in parts that can pick up where they stopped, and
images resized on download. Buckets, plain uploads and signed links are in the API reference at `/openapi/v1.json`.

## Resumable uploads (tus)

Large files go up in parts with the [tus 1.0 protocol](https://tus.io/protocols/resumable-upload). If the connection
drops, the client asks how far the server got and sends the rest. Any tus client works, such as `tus-js-client` or
Uppy. The server supports core, `creation`, `creation-with-upload`, `termination` and `expiration`.

| Endpoint | For |
| --- | --- |
| `POST /v1/projects/{id}/storage/upload/resumable` | The studio, browser apps (CORS) and app users. |
| `POST /storage/v1/upload/resumable` | Supabase's path. The project comes from the key. |

Send `Tus-Resumable: 1.0.0`, `Upload-Length` (the whole file, in bytes) and `Upload-Metadata` with base64 values:

| Key | |
| --- | --- |
| `bucketName` | Required. |
| `objectName` | Required. The file's path in the bucket, such as `2026/invoice-0042.pdf`. |
| `contentType` | Optional. Defaults to `application/octet-stream`. |
| `cacheControl` | Optional. Seconds; the file is served with `Cache-Control: max-age=…`. |

A file already at the path is replaced, as with `PUT …/files/{path}`. Send `x-upsert: false` (on either kind of
upload) to refuse that with `409`.

The answer is `201` with `Location`, the upload's address. Send the bytes with `PATCH` to that address, with
`Upload-Offset` (where they start) and `Content-Type: application/offset+octet-stream`. `HEAD` says where the upload is
up to. `DELETE` cancels it. Clients that can only send `POST` may send `X-HTTP-Method-Override`.

```sh
curl -i -X POST "$URL/v1/projects/$PROJECT/storage/upload/resumable" \
  -H "Authorization: Bearer $KEY" -H "Tus-Resumable: 1.0.0" -H "Upload-Length: 12" \
  -H "Upload-Metadata: bucketName $(printf receipts | base64),objectName $(printf r-1001.txt | base64)"
```

The rules are the same as for `PUT …/files/{path}`, and they are checked twice: when the upload starts and when its
last byte arrives. A key needs a write grant on `bucket:<name>`; if the grant says its changes need approval, the finished
upload is held (see below). App users may write only in their
own folder. The bucket's types and size limit hold. The project's storage quota holds. If a rule fails at the end (a
grant was taken away, or the quota filled up meanwhile), the upload is refused and its parts are deleted. The file
appears only when it is complete. It is written to the audit log as `file.uploaded` with its SHA-256 and the detail
`resumable`, and the last `PATCH` answers with `X-Anchorbase-Sha256`.

Only the key, person or app user who started an upload can continue it. Other callers get `404`.

Parts are kept in the region's blob store under `resumable/{project}/{upload}/`, so an upload continues after a
restart, on any server of the region. If a request breaks part way, the bytes that arrived are kept.

| Setting (`Anchorbase:Storage:Resumable:`) | Default | |
| --- | --- | --- |
| `ExpiryHours` | 24 | An unfinished upload is deleted this long after it started (`Upload-Expires`). |
| `MaxPendingPerProject` | 20 | Unfinished uploads a project may have at once (`429` past it). |
| `MaxPendingBytesPerProject` | 20 GB | Their total size once finished (`413` past it). |
| `MaxParts` | 10,000 | Requests one upload may take. |
| `SweepMinutes` | 10 | How often expired uploads are cleaned up. 0 turns the sweep off. |

Errors: `409` the offset is not where the upload is; `410` it has expired; `412` another tus version; `415` the
wrong content type on `PATCH`; `423` another request for the same upload is still running (try again).

## Image transformations

Images are resized and converted as they are downloaded, with the same access checks as the file itself:

| Endpoint | Access |
| --- | --- |
| `GET /storage/v1/render/image/public/{project}/{bucket}/{path}` | Public buckets. |
| `GET /storage/v1/render/image/signed/{project}/{bucket}/{path}?exp=…&sig=…` | A signed link. |
| `GET /storage/v1/render/image/authenticated/{project}/{bucket}/{path}` | A key, app user or studio sign-in. |

The usual download paths take the same options in their query too: `/storage/v1/public/…`, `/storage/v1/signed/…`
and `/v1/projects/{id}/buckets/{bucket}/files/{path}`.

| Option | |
| --- | --- |
| `width`, `height` | 1 to 2,500 pixels. With one, the other keeps the image's shape. |
| `resize` | `cover` (default) fills the size and crops the middle; `contain` fits inside it; `fill` stretches to it. |
| `quality` | 20 to 100, default 80. For JPEG and WebP. |
| `format` | `origin` (default: the file's own type; PNG for types that cannot be written), `webp`, `png` or `jpeg`. |

```
/storage/v1/render/image/public/prj_x/products/kettle.jpg?width=400&height=400&resize=cover&format=webp
```

To sign a link to a resized image, add `transform` when signing:
`POST /v1/projects/{id}/buckets/{bucket}/sign` with `{ "path": "lamp.png", "expiresIn": 3600, "transform": { "width": 200 } }`.
The signature covers the file, not the size: whoever has the link may ask for other sizes of the same file.

Photos are turned upright from their EXIF orientation. Animated images give their first frame. SVG files are not
transformed.

Results are kept in the blob store under `transforms/{project}/{blob}/`, so the same request again is a plain read.
A new upload has a new blob, so a changed file never shows an old result; the old results are deleted with the old
blob, and when the file is deleted.

Limits that keep a hostile image from taking the server down (`Anchorbase:Storage:Transforms:`):

| Setting | Default | |
| --- | --- | --- |
| `Enabled` | true | |
| `MaxInputBytes` | 25 MB | Larger files are refused (`413 too_large`). |
| `MaxInputPixels` | 40 million | Checked from the header before decoding (`413 too_many_pixels`). |
| `MaxDimension` | 2,500 | The largest width or height asked for, or produced. |
| `MaxOutputBytes` | 20 MB | |
| `TimeoutSeconds` | 15 | Longer work is refused (`422 too_slow`). |
| `Concurrency` | one per processor | Transformations at once on a server (`503 busy` when all are taken for too long). |

A file that is not an image, or cannot be read as one, is refused with `422 not_an_image`. The work is done with
SkiaSharp (MIT); the Docker image carries its Linux library.

## Uploads that wait for approval

When an agent's grant on `bucket:<name>` says `requireApproval: true`, its uploads and deletes wait for a person, like
its row changes. An upload is kept apart in the blob store, not as a file: it is not listed, cannot be downloaded, and
replaces nothing. The answer is `202` with `{ "status": "pending", "proposal": { … }, "file": { size, contentType, sha256 } }`
(a resumable upload's last `PATCH` answers `204` with `X-Anchorbase-Proposal: chg_…`). Send `x-reason` with the
request to tell the approver why.

The approver sees it in **Approvals** and can open the held content first with `GET /proposals/{id}/file` (images are
shown; anything else downloads, never opened as a page). Approved, it becomes the file in one audited write, as the
approver, with the agent named; if the bucket went or the quota filled meanwhile it is marked conflicted. Rejected or
withdrawn (`POST /proposals/{id}/withdraw`), its held content is deleted. A delete that needs approval works the same
way and removes the file only when approved.

## In the studio

Files of 6 MB or more upload in parts, with progress and a cancel button. A dropped connection is retried from where
the server got to. After closing the page, choose the same file again to pick up an unfinished upload. Images in a
bucket show a thumbnail made by the transformations, and the link dialog can add a size and format to the link.
