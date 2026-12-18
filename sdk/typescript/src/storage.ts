import { Core, Result, encodePath } from "./core.js";

export interface Bucket {
  name: string;
  public: boolean;
  maxBytes: number;
  allowedTypes: string[];
  createdAt: string;
  files: number;
  bytes: number;
}

export interface FileObject {
  bucket: string;
  path: string;
  size: number;
  contentType: string;
  /** SHA-256 of the contents, also kept in the audit log. */
  sha256: string;
  version: number;
  updatedAt: string;
  updatedBy: string;
}

function strip<T>(r: { data: T | null; error: Result<T>["error"]; status: number }): Result<T> {
  return { data: r.data, error: r.error, status: r.status };
}

/** Files in one bucket. */
export class BucketClient {
  constructor(private readonly core: Core, readonly bucket: string) {}

  private async path(rest = ""): Promise<string> {
    return this.core.projectPath(`/buckets/${encodeURIComponent(this.bucket)}${rest}`);
  }

  /** Stores a file. Uploading to a path that has a file replaces it (status 200 instead of 201). */
  async upload(path: string, body: BodyInit, options: { contentType?: string } = {}): Promise<Result<FileObject>> {
    const type = options.contentType ?? (typeof Blob !== "undefined" && body instanceof Blob && body.type ? body.type : "application/octet-stream");
    return strip(await this.core.request<FileObject>("PUT", await this.path(`/files/${encodePath(path)}`),
      { rawBody: body, headers: { "content-type": type } }));
  }

  /** The file's contents, as a Blob. */
  async download(path: string): Promise<Result<Blob>> {
    return strip(await this.core.request<Blob>("GET", await this.path(`/files/${encodePath(path)}`), { binary: true, headers: { accept: "*/*" } }));
  }

  /** Files in the bucket, optionally only those under a prefix. */
  async list(options: { prefix?: string } = {}): Promise<Result<FileObject[]>> {
    return strip(await this.core.request<FileObject[]>("GET", await this.path("/files"), { query: { prefix: options.prefix } }));
  }

  /** Deletes a file. */
  async remove(path: string): Promise<Result<unknown>> {
    return strip(await this.core.request("DELETE", await this.path(`/files/${encodePath(path)}`)));
  }

  /** A link anyone can use to download the file until it expires (`expiresIn` seconds, default 3600). */
  async createSignedUrl(path: string, expiresIn = 3600): Promise<Result<{ signedUrl: string; expiresAt: string }>> {
    const r = await this.core.request<{ url: string; expiresAt: string }>("POST", await this.path("/sign"), { body: { path, expiresIn } });
    return { data: r.data ? { signedUrl: r.data.url, expiresAt: r.data.expiresAt } : null, error: r.error, status: r.status };
  }

  /** The address of a file in a public bucket. */
  async getPublicUrl(path: string): Promise<{ data: { publicUrl: string } }> {
    const project = await this.core.project();
    return { data: { publicUrl: `${this.core.url}/storage/v1/public/${encodeURIComponent(project)}/${encodeURIComponent(this.bucket)}/${encodePath(path)}` } };
  }
}

/** Buckets and files. */
export class StorageClient {
  constructor(private readonly core: Core) {}

  /** The files in one bucket. */
  from(bucket: string): BucketClient {
    return new BucketClient(this.core, bucket);
  }

  async listBuckets(): Promise<Result<Bucket[]>> {
    return strip(await this.core.request<Bucket[]>("GET", await this.core.projectPath("/buckets")));
  }

  /** Makes a bucket (project admins). `public` files can be read without a key; `maxBytes` and `allowedTypes` limit uploads. */
  async createBucket(name: string, options: { public?: boolean; maxBytes?: number; allowedTypes?: string[] } = {}): Promise<Result<Bucket>> {
    return strip(await this.core.request<Bucket>("POST", await this.core.projectPath("/buckets"), { body: { name, ...options } }));
  }

  /** Deletes a bucket (project admins). */
  async deleteBucket(name: string): Promise<Result<unknown>> {
    return strip(await this.core.request("DELETE", await this.core.projectPath(`/buckets/${encodeURIComponent(name)}`)));
  }
}
