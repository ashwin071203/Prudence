import { describe, expect, it } from 'vitest'
import { formatKpi } from './AnalyticsPage'

describe('formatKpi', () => {
  it('formats each KPI unit and shows missing values as a dash', () => {
    expect(formatKpi({ unit: '%' }, 0.5)).toBe('50%')
    expect(formatKpi({ unit: '%' }, 0.8333)).toBe('83.3%')
    expect(formatKpi({ unit: 'days' }, 12.46)).toBe('12.5 d')
    expect(formatKpi({ unit: 'hours' }, 3)).toBe('3 h')
    expect(formatKpi({ unit: 'score' }, 0.12345)).toBe('0.123')
    expect(formatKpi({ unit: 'items' }, 2)).toBe('2')
    expect(formatKpi({ unit: 'items' }, null)).toBe('—')
  })
})
