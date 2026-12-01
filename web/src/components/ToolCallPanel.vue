<script setup lang="ts">
import { computed, ref } from 'vue'
import StatusBadge from './StatusBadge.vue'

const props = defineProps<{
  title: string
  kind?: string | null
  status?: string | null
  payload: unknown
}>()

const expanded = ref(false)
const serialized = computed(() => {
  try {
    return JSON.stringify(props.payload, null, 2)
  } catch {
    return String(props.payload)
  }
})
const showFull = ref(false)
const limit = 2000
const truncated = computed(() => serialized.value.length > limit)
const displayText = computed(() =>
  showFull.value || !truncated.value
    ? serialized.value
    : serialized.value.slice(0, limit) + '\n…（长日志已折叠，点击展开全部）',
)
const tone = computed(() => {
  const s = (props.status || '').toLowerCase()
  if (s === 'completed' || s === 'succeeded') return 'success'
  if (s === 'failed' || s === 'error') return 'danger'
  if (s === 'in_progress' || s === 'running' || s === 'pending') return 'info'
  return 'neutral'
})
</script>

<template>
  <div class="tool-panel" :class="{ expanded }">
    <button
      type="button"
      class="tool-panel-toggle"
      @click="expanded = !expanded"
    >
      <span class="tool-chevron" aria-hidden="true">
        <svg width="12" height="12" viewBox="0 0 12 12" fill="none">
          <path
            d="M4.5 2.5L8 6L4.5 9.5"
            stroke="currentColor"
            stroke-width="1.5"
            stroke-linecap="round"
            stroke-linejoin="round"
          />
        </svg>
      </span>
      <span class="tool-title">{{ title }}</span>
      <span v-if="kind" class="badge neutral">{{ kind }}</span>
      <StatusBadge v-if="status" :tone="tone">{{ status }}</StatusBadge>
    </button>
    <Transition name="collapse-kinetic">
      <div v-if="expanded" class="tool-panel-body">
        <pre>{{ displayText }}</pre>
        <button
          v-if="truncated"
          type="button"
          class="text-button"
          @click="showFull = !showFull"
        >
          {{ showFull ? '收起完整日志' : '加载完整日志' }}
        </button>
      </div>
    </Transition>
  </div>
</template>
