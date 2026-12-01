<script setup lang="ts">
import { ref } from 'vue'
import type { TaskInputDto, TaskInputKind } from '../api/contracts.generated'
import { api, message } from '../api/client'
import { useFeedback } from '../stores/feedback'

const props = withDefaults(
  defineProps<{
    taskId: string
    version: number
    kind?: TaskInputKind
    maxLength?: number
    placeholder?: string
    buttonLabel?: string
    disabled?: boolean
  }>(),
  {
    kind: 'Supplement',
    maxLength: 10000,
    placeholder: '补充说明或调整任务要求…',
    buttonLabel: '发送',
    disabled: false,
  },
)

const emit = defineEmits<{
  submitted: [input: TaskInputDto]
}>()

const feedback = useFeedback()
const content = ref('')
const busy = ref(false)
const error = ref('')
const statusMessage = ref('')
let previousSignature = ''
let operationId = ''

async function submit() {
  const text = content.value.trim()
  if (!text || busy.value || props.disabled) return
  const signature = JSON.stringify({
    taskId: props.taskId,
    version: props.version,
    kind: props.kind,
    text,
  })
  if (signature !== previousSignature) {
    previousSignature = signature
    operationId = crypto.randomUUID()
  }

  busy.value = true
  error.value = ''
  statusMessage.value = '发送中…'
  try {
    const result = await api<TaskInputDto>(`/tasks/${props.taskId}/inputs`, 'POST', {
      operationId,
      expectedVersion: props.version,
      kind: props.kind,
      content: text,
      attachmentIds: [],
    })
    previousSignature = ''
    content.value = ''
    statusMessage.value = '已保存，等待投递或调度处理'
    feedback.success('补充内容已加入任务调度上下文。', '输入已提交')
    emit('submitted', result)
  } catch (e) {
    const msg = message(e)
    error.value = msg
    statusMessage.value = ''
    feedback.error(msg, '提交失败')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <form class="composer" @submit.prevent="submit">
    <div class="composer-row">
      <textarea
        v-model="content"
        :maxlength="maxLength"
        :placeholder="placeholder"
        :disabled="busy || disabled"
        rows="2"
        aria-label="任务输入内容"
      />
      <button
        type="submit"
        class="primary"
        :disabled="busy || disabled || !content.trim()"
      >
        {{ busy ? '发送中…' : buttonLabel }}
      </button>
    </div>
    <div class="composer-meta small muted">
      <span class="mono">{{ content.length }} / {{ maxLength }}</span>
    </div>
    <p v-if="statusMessage" class="success-text" role="status">
      {{ statusMessage }}
    </p>
    <p v-if="error" class="error-text" role="alert">{{ error }}</p>
  </form>
</template>
