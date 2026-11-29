import type { HealthResponse } from './contracts.generated'

export async function getHealth(signal?: AbortSignal): Promise<HealthResponse> {
  const response = await fetch('/api/health', { signal })
  if (!response.ok) throw new Error(`服务响应异常（HTTP ${response.status}）`)
  return response.json() as Promise<HealthResponse>
}
