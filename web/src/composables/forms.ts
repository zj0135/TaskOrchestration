import { onBeforeUnmount, watch, type Ref } from 'vue'
import { onBeforeRouteLeave } from 'vue-router'
import { useFeedback } from '../stores/feedback'

export function guardDraft(dirty: Ref<boolean>) {
  const feedback = useFeedback()
  const confirm = async () => {
    if (!dirty.value) return true
    return feedback.confirm({
      title: '放弃未保存的修改？',
      message: '当前页面仍有尚未保存的草稿内容，继续操作将丢失这些更改。',
      confirmText: '放弃修改',
      cancelText: '继续编辑',
      tone: 'warning',
    })
  }
  const unload = (event: BeforeUnloadEvent) => {
    if (dirty.value) {
      event.preventDefault()
      event.returnValue = ''
    }
  }
  window.addEventListener('beforeunload', unload)
  onBeforeUnmount(() => window.removeEventListener('beforeunload', unload))
  onBeforeRouteLeave(confirm)
  return confirm
}

export function poll(action: () => Promise<void>, milliseconds = 4000) {
  let stopped = false
  let timer: ReturnType<typeof setTimeout>
  async function tick() {
    try {
      await action()
    } finally {
      if (!stopped) timer = setTimeout(tick, milliseconds)
    }
  }
  void tick()
  onBeforeUnmount(() => {
    stopped = true
    clearTimeout(timer)
  })
}

export function selectionEpoch<T>(selected: Ref<T>) {
  let epoch = 0
  watch(selected, () => epoch++, { flush: 'sync' })
  onBeforeUnmount(() => epoch++)
  return () => {
    const current = epoch
    return () => current === epoch
  }
}

export function parseObject(
  value: string,
  label: string,
): Record<string, string> {
  const parsed: unknown = JSON.parse(value || '{}')
  if (
    !parsed ||
    Array.isArray(parsed) ||
    typeof parsed !== 'object' ||
    Object.values(parsed).some((v) => typeof v !== 'string')
  )
    throw new Error(`${label}需要 JSON 对象，值必须是字符串。`)
  return parsed as Record<string, string>
}

export const date = (value?: string | null) =>
  value ? new Date(value).toLocaleString('zh-CN', { hour12: false }) : '未知'
