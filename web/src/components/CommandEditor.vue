<script setup lang="ts">
import StringArrayEditor from './StringArrayEditor.vue'

export interface CommandDraft {
  executable: string
  arguments: string[]
  workingDirectory: string | null
  environmentJson: string
  timeoutSeconds: number
}

defineProps<{ commands: CommandDraft[]; label: string }>()
const emit = defineEmits<{ 'update:commands': [value: CommandDraft[]] }>()
</script>

<template>
  <div class="command-list">
    <p v-if="!commands.length" class="muted small empty-inline">未配置{{ label }}</p>
    <TransitionGroup name="list-kinetic" tag="div" class="command-stack">
      <div v-for="(command, index) in commands" :key="index" class="command-card">
        <div class="section-title">
          <strong class="mono">{{ label }} #{{ index + 1 }}</strong>
          <button
            type="button"
            class="text-button danger-text"
            @click="
              emit(
                'update:commands',
                commands.filter((_, i) => i !== index),
              )
            "
          >
            删除
          </button>
        </div>
        <label>
          启动程序
          <input
            v-model="command.executable"
            required
            placeholder="例如 dotnet、node 或程序绝对路径"
            class="mono"
          />
        </label>
        <label>参数数组</label>
        <StringArrayEditor v-model="command.arguments" label="参数" />
        <div class="form-grid">
          <label>
            相对工作目录
            <input
              v-model="command.workingDirectory"
              placeholder="默认代码根目录"
              class="mono"
            />
          </label>
          <label>
            超时（秒）
            <input
              v-model.number="command.timeoutSeconds"
              type="number"
              min="1"
              required
            />
          </label>
        </div>
        <details>
          <summary>环境变量</summary>
          <textarea
            v-model="command.environmentJson"
            rows="3"
            aria-label="命令环境变量 JSON"
            spellcheck="false"
            class="mono"
          />
        </details>
      </div>
    </TransitionGroup>
    <button
      type="button"
      class="secondary"
      @click="
        emit('update:commands', [
          ...commands,
          {
            executable: '',
            arguments: [],
            workingDirectory: null,
            environmentJson: '{}',
            timeoutSeconds: 300,
          },
        ])
      "
    >
      ＋ 添加{{ label }}
    </button>
  </div>
</template>
