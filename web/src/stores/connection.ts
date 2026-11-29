import { defineStore } from 'pinia'
import { ref } from 'vue'
import { getHealth } from '../api/client'
import type { HealthResponse } from '../api/contracts.generated'

export const useConnectionStore = defineStore('connection', () => {
  const health = ref<HealthResponse | null>(null)
  const loading = ref(false)
  const error = ref<string | null>(null)
  async function refresh() {
    if (loading.value) return
    loading.value = true
    error.value = null
    try {
      health.value = await getHealth(AbortSignal.timeout(5000))
    } catch (cause) {
      health.value = null
      error.value = cause instanceof Error ? cause.message : '无法连接服务'
    } finally {
      loading.value = false
    }
  }
  return { health, loading, error, refresh }
})
