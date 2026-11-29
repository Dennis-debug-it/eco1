import React from 'react'
import ReactDOM from 'react-dom/client'
import { BrowserRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import App from './App'
import { AuthProvider } from './lib/auth'
import './styles.css'
import { tokenStore } from './lib/api'

// The operator console opens support sessions as /support-session#token=…: keep the token in this tab only, and drop it
// from the address so it isn't left in history.
if (location.pathname === '/support-session') {
  const token = new URLSearchParams(location.hash.slice(1)).get('token')
  if (token) tokenStore.startSupport(token)
  history.replaceState(null, '', '/')
}

const queryClient = new QueryClient({ defaultOptions: { queries: { retry: 1, staleTime: 15_000, refetchOnWindowFocus: false } } })

ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    <QueryClientProvider client={queryClient}>
      <BrowserRouter>
        <AuthProvider>
          <App />
        </AuthProvider>
      </BrowserRouter>
    </QueryClientProvider>
  </React.StrictMode>,
)
