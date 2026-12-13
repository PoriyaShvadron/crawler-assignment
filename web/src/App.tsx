import { Link, NavLink, Route, Routes } from 'react-router-dom';
import { History } from './pages/History';
import { JobDetails } from './pages/JobDetails';
import { StartCrawl } from './pages/StartCrawl';

export default function App() {
  return (
    <>
      <header className="topbar">
        <span className="brand">Web Crawler</span>
        <nav>
          <NavLink to="/" end>
            Start Crawl
          </NavLink>
          <NavLink to="/history">History</NavLink>
        </nav>
      </header>
      <main>
        <Routes>
          <Route path="/" element={<StartCrawl />} />
          <Route path="/jobs/:jobId" element={<JobDetails />} />
          <Route path="/history" element={<History />} />
          <Route
            path="*"
            element={
              <p>
                Page not found. <Link to="/">Start a crawl</Link>
              </p>
            }
          />
        </Routes>
      </main>
    </>
  );
}
