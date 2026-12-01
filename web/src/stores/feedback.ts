import { defineStore } from 'pinia'
import { ref } from 'vue'

export type ToastTone = 'success' | 'error' | 'warning' | 'info'
export type DialogTone = 'primary' | 'danger' | 'warning' | 'info'

export interface ToastItem {
  id: string
  title?: string
  message: string
  tone: ToastTone
  duration: number
}

export interface DialogOptions {
  title: string
  message: string
  detail?: string
  confirmText?: string
  cancelText?: string
  tone?: DialogTone
}

interface ActiveDialog {
  mode: 'confirm' | 'alert'
  title: string
  message: string
  detail?: string
  confirmText: string
  cancelText: string
  tone: DialogTone
  resolve: (value: boolean) => void
}

export const useFeedback = defineStore('feedback', () => {
  const toasts = ref<ToastItem[]>([])
  const activeDialog = ref<ActiveDialog | null>(null)
  const timers = new Map<string, ReturnType<typeof setTimeout>>()

  function dismissToast(id: string) {
    const timer = timers.get(id)
    if (timer) {
      clearTimeout(timer)
      timers.delete(id)
    }
    toasts.value = toasts.value.filter((t) => t.id !== id)
  }

  function notify(
    message: string,
    options?: { title?: string; tone?: ToastTone; duration?: number },
  ) {
    if (!message) return ''
    const id = crypto.randomUUID()
    const tone = options?.tone ?? 'info'
    const duration = options?.duration ?? (tone === 'error' ? 5600 : 3800)
    const item: ToastItem = {
      id,
      title: options?.title,
      message,
      tone,
      duration,
    }
    toasts.value = [...toasts.value.slice(-4), item]
    if (duration > 0) {
      const timer = setTimeout(() => dismissToast(id), duration)
      timers.set(id, timer)
    }
    return id
  }

  const success = (message: string, title = '操作成功') =>
    notify(message, { title, tone: 'success' })
  const error = (message: string, title = '操作失败') =>
    notify(message, { title, tone: 'error', duration: 6000 })
  const warning = (message: string, title = '注意事项') =>
    notify(message, { title, tone: 'warning', duration: 4800 })
  const info = (message: string, title = '系统提示') =>
    notify(message, { title, tone: 'info' })

  function confirm(options: DialogOptions): Promise<boolean> {
    if (activeDialog.value) {
      activeDialog.value.resolve(false)
    }
    return new Promise<boolean>((resolve) => {
      activeDialog.value = {
        mode: 'confirm',
        title: options.title,
        message: options.message,
        detail: options.detail,
        confirmText: options.confirmText ?? '确认执行',
        cancelText: options.cancelText ?? '取消',
        tone: options.tone ?? 'primary',
        resolve,
      }
    })
  }

  function alert(options: Omit<DialogOptions, 'cancelText'>): Promise<void> {
    if (activeDialog.value) {
      activeDialog.value.resolve(false)
    }
    return new Promise<void>((resolve) => {
      activeDialog.value = {
        mode: 'alert',
        title: options.title,
        message: options.message,
        detail: options.detail,
        confirmText: options.confirmText ?? '我知道了',
        cancelText: '',
        tone: options.tone ?? 'info',
        resolve: () => resolve(),
      }
    })
  }

  function resolveDialog(accepted: boolean) {
    const dialog = activeDialog.value
    if (!dialog) return
    activeDialog.value = null
    dialog.resolve(accepted)
  }

  return {
    toasts,
    activeDialog,
    notify,
    success,
    error,
    warning,
    info,
    dismissToast,
    confirm,
    alert,
    resolveDialog,
  }
})
