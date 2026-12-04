import { useId, useState } from 'react'
import type { QuestionValue, UserQuestion } from './bridge'

export function QuestionForm({ question, onRespond }: {
  question: UserQuestion
  onRespond: (action: 'accept' | 'decline' | 'cancel', values?: Record<string, QuestionValue>) => void
}) {
  const prefix = useId()
  const [values, setValues] = useState<Record<string, string | string[]>>(() => Object.fromEntries(question.fields.map(field => {
    const initial = field.default
    if (field.type === 'array') return [field.name, Array.isArray(initial) ? initial : []]
    if (field.choices) return [field.name, initial == null ? '' : String(field.choices.findIndex(choice => choice.value === initial))]
    return [field.name, initial == null ? '' : String(initial)]
  })))
  const [error, setError] = useState<string | null>(null)
  const update = (name: string, value: string | string[]) => setValues(current => ({ ...current, [name]: value }))
  return <section className="approval question" aria-label="Question from Copilot">
    <div className="approval-heading"><h2>Input requested</h2></div>
    <form onSubmit={event => {
      event.preventDefault()
      setError(null)
      const entries: [string, QuestionValue][] = []
      for (const field of question.fields) {
        const value = values[field.name]
        if (Array.isArray(value)) {
          if ((value.length || field.required) && (value.length < (field.minItems ?? 0) || value.length > (field.maxItems ?? Infinity))) {
            setError(`Choose ${field.minItems ?? 0} to ${field.maxItems ?? field.choices?.length ?? 0} options for ${field.title}.`)
            return
          }
          if (value.length || field.required) entries.push([field.name, value])
        } else if (value !== '' || field.required) {
          if (field.type === 'string' && !field.choices && (Array.from(value).length < (field.minLength ?? 0) || Array.from(value).length > (field.maxLength ?? Infinity))) {
            setError(`Check the text length for ${field.title}.`)
            return
          }
          entries.push([field.name, field.type === 'boolean' ? value === 'true'
            : field.type === 'number' || field.type === 'integer' ? Number(value)
              : field.choices ? field.choices[Number(value)].value : value])
        }
      }
      onRespond('accept', Object.fromEntries(entries))
    }}>
      <div className="question-fields">
        <p className="question-message">{question.message}</p>
        {question.source && <p className="question-source">Source: {question.source}</p>}
        <p className="question-source">Answers are sent to Copilot or the requesting tool. Do not enter passwords or secrets.</p>
        {question.fields.map((field, index) => {
          const id = `${prefix}-${index}`
          const label = `${field.title}${field.required ? ' (required)' : ''}`
          const value = values[field.name]
          const descriptionId = field.description ? `${id}-description` : undefined
          return <div className="question-field" key={field.name}>
            {field.type === 'array' ? <fieldset aria-describedby={descriptionId}>
              <legend>{label}</legend>
              {field.choices?.map(choice => <label className="question-choice" key={choice.value}>
                <input type="checkbox" checked={Array.isArray(value) && value.includes(choice.value)} onChange={event => {
                  const selected = Array.isArray(value) ? value : []
                  update(field.name, event.target.checked ? [...selected, choice.value] : selected.filter(item => item !== choice.value))
                }} />{choice.title}
              </label>)}
            </fieldset> : <>
              <label htmlFor={id}>{label}</label>
              {field.choices || field.type === 'boolean'
                ? <select id={id} aria-describedby={descriptionId} required={field.required} value={value} onChange={event => update(field.name, event.target.value)}>
                  <option value="">Choose an answer</option>
                  {field.choices ? field.choices.map((choice, choiceIndex) => <option key={choice.value} value={String(choiceIndex)}>{choice.title}</option>)
                    : <><option value="true">Yes</option><option value="false">No</option></>}
                </select>
                : <input id={id} aria-describedby={descriptionId} type={field.type === 'string' ? 'text' : 'number'} required={field.required}
                  step={field.type === 'integer' ? 1 : 'any'} min={field.minimum ?? undefined} max={field.maximum ?? undefined}
                  maxLength={32000}
                  value={value} onChange={event => update(field.name, event.target.value)} />}
            </>}
            {field.description && <small id={descriptionId}>{field.description}</small>}
          </div>
        })}
        {error && <p role="alert">{error}</p>}
      </div>
      <div className="approval-actions">
        <button type="button" onClick={() => onRespond('cancel')}>Cancel</button>
        <button type="button" onClick={() => onRespond('decline')}>Decline</button>
        <button type="submit" className="primary">Send answers</button>
      </div>
    </form>
  </section>
}
