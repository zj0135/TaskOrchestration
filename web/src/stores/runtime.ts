import { defineStore } from 'pinia'
import { ref } from 'vue'
import { api, message } from '../api/client'
import type { RuntimeStatusDto } from '../api/contracts.generated'

export const useRuntime = defineStore('runtime', () => {
  const status = ref<RuntimeStatusDto | null>(null)
  const error = ref('')
  async function refresh() {
    try {
      status.value = await api<RuntimeStatusDto>('/runtime/status')
      error.value = ''
    } catch (e) {
      error.value = message(e)
      status.value = null
    }
  }
  return { status, error, refresh }
})
