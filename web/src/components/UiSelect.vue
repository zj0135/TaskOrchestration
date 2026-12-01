<script setup lang="ts">
import {
  computed,
  nextTick,
  onMounted,
  onUnmounted,
  ref,
  watch,
  type CSSProperties,
} from 'vue'
import type { BadgeTone } from '../composables/tasks'

export interface SelectOption {
  value: string
  label: string
  meta?: string
  badge?: string
  tone?: BadgeTone
  disabled?: boolean
}

const props = withDefaults(
  defineProps<{
    modelValue: string
    options: SelectOption[]
    placeholder?: string
    disabled?: boolean
    searchable?: boolean
    ariaLabel?: string
    compact?: boolean
  }>(),
  {
    placeholder: '请选择…',
    disabled: false,
    searchable: false,
    ariaLabel: '下拉选择',
    compact: false,
  },
)

const emit = defineEmits<{
  'update:modelValue': [value: string]
  change: [value: string]
}>()

const open = ref(false)
const query = ref('')
const highlightedIndex = ref(-1)
const triggerRef = ref<HTMLButtonElement | null>(null)
const menuRef = ref<HTMLDivElement | null>(null)
const searchInputRef = ref<HTMLInputElement | null>(null)
const menuStyle = ref<CSSProperties>({})
const placeAbove = ref(false)

const selectedOption = computed(
  () => props.options.find((opt) => opt.value === props.modelValue) ?? null,
)

const showSearch = computed(
  () => props.searchable || props.options.length > 7,
)

const filteredOptions = computed(() => {
  const q = query.value.trim().toLowerCase()
  if (!q) return props.options
  return props.options.filter(
    (opt) =>
      opt.label.toLowerCase().includes(q) ||
      (opt.meta?.toLowerCase().includes(q) ?? false) ||
      (opt.badge?.toLowerCase().includes(q) ?? false),
  )
})

function updatePosition() {
  const trigger = triggerRef.value
  if (!trigger) return
  const rect = trigger.getBoundingClientRect()
  const viewportH = window.innerHeight
  const viewportW = window.innerWidth
  const estimatedHeight = Math.min(320, Math.max(120, filteredOptions.value.length * 44 + 64))
  const spaceBelow = viewportH - rect.bottom - 12
  const spaceAbove = rect.top - 12

  placeAbove.value = spaceBelow < estimatedHeight && spaceAbove > spaceBelow
  const maxHeight = Math.max(140, Math.min(320, placeAbove.value ? spaceAbove : spaceBelow))
  const width = Math.max(rect.width, props.compact ? 180 : rect.width)
  const left = Math.min(rect.left, Math.max(12, viewportW - width - 12))

  menuStyle.value = {
    position: 'fixed',
    left: `${left}px`,
    width: `${width}px`,
    maxHeight: `${maxHeight}px`,
    ...(placeAbove.value
      ? { bottom: `${viewportH - rect.top + 6}px` }
      : { top: `${rect.bottom + 6}px` }),
    zIndex: 130,
  }
}

async function openMenu() {
  if (props.disabled) return
  open.value = true
  query.value = ''
  const idx = props.options.findIndex((o) => o.value === props.modelValue)
  highlightedIndex.value = idx >= 0 ? idx : 0
  await nextTick()
  updatePosition()
  if (showSearch.value) {
    searchInputRef.value?.focus()
  }
}

function closeMenu() {
  open.value = false
  query.value = ''
}

function toggleMenu() {
  if (open.value) closeMenu()
  else void openMenu()
}

function selectOption(opt: SelectOption) {
  if (opt.disabled) return
  emit('update:modelValue', opt.value)
  emit('change', opt.value)
  closeMenu()
  triggerRef.value?.focus()
}

function onTriggerKeyDown(e: KeyboardEvent) {
  if (props.disabled) return
  if (e.key === 'ArrowDown' || e.key === 'Enter' || e.key === ' ') {
    e.preventDefault()
    if (!open.value) void openMenu()
  } else if (e.key === 'Escape' && open.value) {
    e.preventDefault()
    closeMenu()
  }
}

function onMenuKeyDown(e: KeyboardEvent) {
  const list = filteredOptions.value
  if (!list.length) {
    if (e.key === 'Escape') closeMenu()
    return
  }
  if (e.key === 'ArrowDown') {
    e.preventDefault()
    highlightedIndex.value = (highlightedIndex.value + 1) % list.length
  } else if (e.key === 'ArrowUp') {
    e.preventDefault()
    highlightedIndex.value =
      (highlightedIndex.value - 1 + list.length) % list.length
  } else if (e.key === 'Enter') {
    e.preventDefault()
    const target = list[highlightedIndex.value]
    if (target) selectOption(target)
  } else if (e.key === 'Escape') {
    e.preventDefault()
    closeMenu()
    triggerRef.value?.focus()
  }
}

function onClickOutside(e: MouseEvent) {
  if (!open.value) return
  const target = e.target as Node
  if (
    triggerRef.value?.contains(target) ||
    menuRef.value?.contains(target)
  ) {
    return
  }
  closeMenu()
}

function onViewportChange() {
  if (open.value) updatePosition()
}

function onWindowKeyDown(e: KeyboardEvent) {
  if (open.value && e.key === 'Escape') {
    e.preventDefault()
    e.stopPropagation()
    closeMenu()
    triggerRef.value?.focus()
  }
}

watch(filteredOptions, () => {
  if (highlightedIndex.value >= filteredOptions.value.length) {
    highlightedIndex.value = Math.max(0, filteredOptions.value.length - 1)
  }
  if (open.value) void nextTick(updatePosition)
})

onMounted(() => {
  document.addEventListener('mousedown', onClickOutside)
  window.addEventListener('keydown', onWindowKeyDown, true)
  window.addEventListener('resize', onViewportChange, { passive: true })
  window.addEventListener('scroll', onViewportChange, true)
})

onUnmounted(() => {
  document.removeEventListener('mousedown', onClickOutside)
  window.removeEventListener('keydown', onWindowKeyDown, true)
  window.removeEventListener('resize', onViewportChange)
  window.removeEventListener('scroll', onViewportChange, true)
})
</script>

<template>
  <div class="ui-select" :class="{ open, disabled, compact }">
    <button
      ref="triggerRef"
      type="button"
      class="ui-select-trigger"
      :aria-label="ariaLabel"
      :aria-expanded="open"
      aria-haspopup="listbox"
      :disabled="disabled"
      @click="toggleMenu"
      @keydown="onTriggerKeyDown"
    >
      <span class="ui-select-value" :class="{ placeholder: !selectedOption }">
        <span class="ui-select-label">{{
          selectedOption ? selectedOption.label : placeholder
        }}</span>
        <span
          v-if="selectedOption?.badge"
          class="badge"
          :class="selectedOption.tone ?? 'neutral'"
        >
          {{ selectedOption.badge }}
        </span>
      </span>
      <svg
        class="ui-select-caret"
        width="14"
        height="14"
        viewBox="0 0 14 14"
        fill="none"
        aria-hidden="true"
      >
        <path
          d="M3.5 5.25L7 8.75L10.5 5.25"
          stroke="currentColor"
          stroke-width="1.6"
          stroke-linecap="round"
          stroke-linejoin="round"
        />
      </svg>
    </button>

    <Teleport to="body">
      <Transition name="dropdown-kinetic">
        <div
          v-if="open"
          ref="menuRef"
          class="ui-select-menu"
          :class="{ 'place-above': placeAbove }"
          :style="menuStyle"
          role="listbox"
          :aria-label="ariaLabel"
          @keydown="onMenuKeyDown"
        >
          <div v-if="showSearch" class="ui-select-search-wrap">
            <input
              ref="searchInputRef"
              v-model="query"
              type="search"
              class="ui-select-search"
              placeholder="输入关键词筛选…"
              aria-label="筛选选项"
            />
          </div>
          <div class="ui-select-options">
            <p v-if="!filteredOptions.length" class="ui-select-empty">
              无匹配选项
            </p>
            <button
              v-for="(opt, idx) in filteredOptions"
              :key="opt.value"
              type="button"
              role="option"
              class="ui-select-option"
              :aria-selected="opt.value === modelValue"
              :class="{
                selected: opt.value === modelValue,
                highlighted: idx === highlightedIndex,
                disabled: opt.disabled,
              }"
              :disabled="opt.disabled"
              @mouseenter="highlightedIndex = idx"
              @click="selectOption(opt)"
            >
              <span class="ui-select-option-main">
                <span class="ui-select-option-label">{{ opt.label }}</span>
                <span v-if="opt.meta" class="ui-select-option-meta mono">{{
                  opt.meta
                }}</span>
              </span>
              <span class="ui-select-option-right">
                <span
                  v-if="opt.badge"
                  class="badge"
                  :class="opt.tone ?? 'neutral'"
                >
                  {{ opt.badge }}
                </span>
                <svg
                  v-if="opt.value === modelValue"
                  class="ui-select-check"
                  width="14"
                  height="14"
                  viewBox="0 0 14 14"
                  fill="none"
                >
                  <path
                    d="M2.8 7.2L5.6 10L11.2 4.4"
                    stroke="currentColor"
                    stroke-width="1.7"
                    stroke-linecap="round"
                    stroke-linejoin="round"
                  />
                </svg>
              </span>
            </button>
          </div>
        </div>
      </Transition>
    </Teleport>
  </div>
</template>
