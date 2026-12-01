import { computed, onMounted, ref, type Ref } from 'vue'
import { api, message, mutation } from '../api/client'
import { useFeedback } from '../stores/feedback'
import { guardDraft } from './forms'

export function useCollection<
  T extends { id: string; name: string; version: number },
  D,
>(
  path: string,
  blank: () => T,
  toDraft: (value: T) => D,
  toValue: (draft: D) => T,
) {
  const feedback = useFeedback()
  const items = ref([]) as Ref<T[]>,
    draft = ref<D | null>(null) as Ref<D | null>,
    saved = ref<T | null>(null) as Ref<T | null>
  const baseline = ref(''),
    search = ref(''),
    loading = ref(true),
    busy = ref(false),
    error = ref(''),
    notice = ref('')
  const dirty = computed(
    () =>
      draft.value !== null && JSON.stringify(draft.value) !== baseline.value,
  )
  const allowLeave = guardDraft(dirty),
    saveMutation = mutation()
  const copy = (value: T): T => JSON.parse(JSON.stringify(value))
  const filtered = computed(() =>
    items.value.filter((item) =>
      item.name.toLowerCase().includes(search.value.toLowerCase()),
    ),
  )

  function applySelection(value: T) {
    saved.value = value.version ? copy(value) : null
    draft.value = toDraft(copy(value))
    baseline.value = JSON.stringify(draft.value)
    error.value = ''
    notice.value = ''
  }

  async function select(value: T) {
    if (busy.value || !(await allowLeave())) return
    applySelection(value)
  }

  async function load() {
    loading.value = true
    try {
      items.value = await api<T[]>(path)
      error.value = ''
    } catch (e) {
      error.value = message(e)
    } finally {
      loading.value = false
    }
  }

  async function reload() {
    if (busy.value || !(await allowLeave())) return
    const id = saved.value?.id
    await load()
    if (error.value) return
    draft.value = null
    baseline.value = ''
    saved.value = null
    const value = items.value.find((x) => x.id === id)
    if (value) applySelection(value)
  }

  async function save() {
    if (!draft.value || busy.value) return
    busy.value = true
    error.value = ''
    notice.value = ''
    try {
      const value = toValue(draft.value)
      const result = await saveMutation<T>(
        saved.value ? `${path}/${saved.value.id}` : path,
        value,
        saved.value?.version ?? 0,
        !saved.value,
      )
      saved.value = result
      draft.value = toDraft(copy(result))
      baseline.value = JSON.stringify(draft.value)
      items.value = [
        ...items.value.filter((x) => x.id !== result.id),
        result,
      ].sort((a, b) => a.name.localeCompare(b.name))
      notice.value = `已保存 · 版本 ${result.version}`
      feedback.success(`${result.name} · 版本 ${result.version}`, '配置已保存')
    } catch (e) {
      const msg = message(e)
      error.value = msg
      feedback.error(msg, '保存失败')
    } finally {
      busy.value = false
    }
  }

  async function discard() {
    if (busy.value || !(await allowLeave())) return
    draft.value = saved.value ? toDraft(copy(saved.value)) : null
    baseline.value = draft.value ? JSON.stringify(draft.value) : ''
    error.value = ''
    notice.value = ''
    feedback.info('已还原到上次保存的配置。', '草稿已还原')
  }

  onMounted(load)
  return {
    items,
    filtered,
    search,
    draft,
    saved,
    dirty,
    loading,
    busy,
    error,
    notice,
    select,
    create: () => select(blank()),
    reload,
    save,
    discard,
  }
}
