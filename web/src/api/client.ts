import type { AttachmentDto, HealthResponse } from './contracts.generated'

export class ApiFailure extends Error {
  constructor(
    message: string,
    public status: number,
    public code: string,
  ) {
    super(message)
  }
}

export async function api<T>(
  path: string,
  method = 'GET',
  body?: unknown,
): Promise<T> {
  const response = await fetch(`/api${path}`, {
    method,
    headers:
      body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal: AbortSignal.timeout(20000),
  })
  if (!response.ok) {
    const error = await response.json().catch(() => ({}))
    throw new ApiFailure(
      error.detail || `请求失败（HTTP ${response.status}）`,
      response.status,
      error.code || 'request_failed',
    )
  }
  const text = await response.text()
  return (text ? JSON.parse(text) : null) as T
}

export function message(error: unknown): string {
  if (error instanceof ApiFailure && error.status === 409)
    return `配置已发生变化或操作冲突，草稿已保留。请重新加载后核对修改。${error.message}`
  if (error instanceof TypeError)
    return '无法连接服务端 API，请检查服务是否在线；当前表单或输入内容已保留。'
  if (error instanceof DOMException && (error.name === 'TimeoutError' || error.name === 'AbortError'))
    return '请求服务端超时，请稍后重试；当前输入内容已保留。'
  return error instanceof Error ? error.message : '请求失败，请重试。'
}

// Preserve the operation ID after an ambiguous network failure, so retrying the same save is safe.
export function mutation() {
  let previous = '',
    operationId = ''
  return async <T>(path: string, value: T, version: number, create = false) => {
    const signature = JSON.stringify({ path, value, version, create })
    if (signature !== previous) {
      previous = signature
      operationId = crypto.randomUUID()
    }
    const result = await api<T>(path, create ? 'POST' : 'PUT', {
      operationId,
      expectedVersion: version,
      value,
    })
    previous = ''
    return result
  }
}

export async function uploadAttachment(file: File): Promise<AttachmentDto> {
  const form = new FormData()
  form.append('file', file)
  const response = await fetch('/api/attachments', {
    method: 'POST',
    body: form,
    signal: AbortSignal.timeout(60000),
  })
  if (!response.ok) {
    const error = await response.json().catch(() => ({}))
    throw new ApiFailure(
      error.detail || `上传失败（HTTP ${response.status}）`,
      response.status,
      error.code || 'upload_failed',
    )
  }
  return response.json() as Promise<AttachmentDto>
}

export async function getHealth(signal?: AbortSignal): Promise<HealthResponse> {
  const response = await fetch('/api/health', { signal })
  if (!response.ok) throw new Error(`服务响应异常（HTTP ${response.status}）`)
  return response.json() as Promise<HealthResponse>
}
