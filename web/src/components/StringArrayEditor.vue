<script setup lang="ts">
defineProps<{ modelValue: string[]; label: string }>()
const emit = defineEmits<{ 'update:modelValue': [value: string[]] }>()
function update(values: string[], index: number, event: Event) {
  emit(
    'update:modelValue',
    values.map((v, i) =>
      i === index ? (event.target as HTMLInputElement).value : v,
    ),
  )
}
</script>
<template>
  <div class="array-editor">
    <div v-for="(value, index) in modelValue" :key="index" class="input-row">
      <input
        :value="value"
        :aria-label="`${label} ${index + 1}`"
        class="mono"
        @input="update(modelValue, index, $event)"
      />
      <button
        type="button"
        class="icon-button danger-hover"
        :aria-label="`删除${label} ${index + 1}`"
        @click="
          emit(
            'update:modelValue',
            modelValue.filter((_, i) => i !== index),
          )
        "
      >
        ×
      </button>
    </div>
    <button
      type="button"
      class="text-button"
      @click="emit('update:modelValue', [...modelValue, ''])"
    >
      ＋ 添加{{ label }}
    </button>
  </div>
</template>
